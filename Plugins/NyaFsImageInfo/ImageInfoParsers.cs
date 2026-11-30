using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsImageInfo
{
    internal static class ImageInfoParsers
    {
        public static bool TryJpeg(byte[] D, out ImageInfo Info)
        {
            Info = null;
            if ((D.Length < 4) || (D[0] != 0xFF) || (D[1] != 0xD8))
                return false;

            var Result = New("JPEG", "image/jpeg", "JPEG");
            var Position = 2;
            var Sof = false;
            while (Position + 4 <= D.Length)
            {
                if (D[Position] != 0xFF)
                {
                    Position++;
                    continue;
                }

                while ((Position < D.Length) && (D[Position] == 0xFF))
                    Position++;
                if (Position >= D.Length)
                    break;

                var Marker = D[Position++];
                if ((Marker == 0xD8) || (Marker == 0xD9) || (Marker == 0x01) ||
                    ((Marker >= 0xD0) && (Marker <= 0xD7)))
                    continue;

                if (Position + 2 > D.Length)
                    break;
                var Length = (D[Position] << 8) | D[Position + 1];
                if ((Length < 2) || (Position + Length > D.Length))
                    break;

                var Segment = Position + 2;
                var SegmentLength = Length - 2;

                if ((Marker == 0xE1) && (SegmentLength >= 6) &&
                    (D[Segment] == 'E') && (D[Segment + 1] == 'x') && (D[Segment + 2] == 'i') &&
                    (D[Segment + 3] == 'f') && (D[Segment + 4] == 0) && (D[Segment + 5] == 0))
                {
                    var Tiff = new byte[SegmentLength - 6];
                    Buffer.BlockCopy(D, Segment + 6, Tiff, 0, Tiff.Length);
                    if (TiffReader.Fill(Tiff, Result))
                        Result.HasExif = true;
                }
                else if ((Marker == 0xE1) && (SegmentLength >= 29) &&
                         Encoding.ASCII.GetString(D, Segment, 29) == "http://ns.adobe.com/xap/1.0/")
                {
                    Result.HasXmp = true;
                }
                else if ((Marker == 0xE2) && (SegmentLength >= 12) &&
                         Encoding.ASCII.GetString(D, Segment, 11) == "ICC_PROFILE")
                {
                    Result.HasIcc = true;
                }
                else if (Marker == 0xFE)
                {
                    Result.Comment = Ascii(D, Segment, SegmentLength);
                }
                else if (IsSof(Marker) && (SegmentLength >= 6))
                {
                    Result.BitDepth = D[Segment];
                    Result.Height = (uint)((D[Segment + 1] << 8) | D[Segment + 2]);
                    Result.Width = (uint)((D[Segment + 3] << 8) | D[Segment + 4]);
                    var Components = D[Segment + 5];
                    Result.Color = Components == 1 ? "Grayscale" : Components == 4 ? "CMYK" : "YCbCr";
                    Result.Progressive = (Marker == 0xC2) || (Marker == 0xC6) || (Marker == 0xCA) || (Marker == 0xCE);
                    Sof = true;
                }

                Position += Length;
                if (Marker == 0xDA)
                    break;
            }

            if (!Sof || (Result.Width == 0) || (Result.Height == 0))
                return false;

            Result.Correct = true;
            Info = Result;
            return true;
        }

        private static bool IsSof(byte Marker) =>
            (Marker == 0xC0) || (Marker == 0xC1) || (Marker == 0xC2) || (Marker == 0xC3) ||
            (Marker == 0xC5) || (Marker == 0xC6) || (Marker == 0xC7) || (Marker == 0xC9) ||
            (Marker == 0xCA) || (Marker == 0xCB) || (Marker == 0xCD) || (Marker == 0xCE) ||
            (Marker == 0xCF);

        public static bool TryPng(byte[] D, out ImageInfo Info)
        {
            Info = null;
            if ((D.Length < 8) || (D[0] != 0x89) || (D[1] != 'P') || (D[2] != 'N') || (D[3] != 'G'))
                return false;

            var Result = New("PNG", "image/png", "Deflate");
            var Position = 8;
            var Ihdr = false;
            while (Position + 12 <= D.Length)
            {
                var Length = ReadBe32(D, Position);
                if ((Length > Int32.MaxValue) || ((long)Position + 12 + Length > D.Length))
                    break;

                var Type = Encoding.ASCII.GetString(D, Position + 4, 4);
                var Data = Position + 8;
                switch (Type)
                {
                    case "IHDR":
                        if (Length < 13)
                            return false;
                        Result.Width = ReadBe32(D, Data);
                        Result.Height = ReadBe32(D, Data + 4);
                        Result.BitDepth = D[Data + 8];
                        var ColorType = D[Data + 9];
                        Result.Color = ColorType == 0 ? "Grayscale" : ColorType == 2 ? "RGB" :
                            ColorType == 3 ? "Palette" : ColorType == 4 ? "Grayscale+Alpha" : "RGBA";
                        Result.HasAlpha = (ColorType == 4) || (ColorType == 6);
                        Result.Progressive = D[Data + 12] != 0;
                        Ihdr = true;
                        break;

                    case "acTL":
                        if (Length >= 4)
                            Result.Frames = (int)Math.Min(ReadBe32(D, Data), 100000u);
                        break;

                    case "eXIf":
                        var Tiff = new byte[Length];
                        Buffer.BlockCopy(D, Data, Tiff, 0, (int)Length);
                        if (TiffReader.Fill(Tiff, Result))
                            Result.HasExif = true;
                        break;

                    case "iCCP":
                        Result.HasIcc = true;
                        break;

                    case "tRNS":
                        Result.HasAlpha = true;
                        break;

                    case "tEXt":
                        ReadPngText(D, Data, (int)Length, Result, false);
                        break;

                    case "zTXt":
                        ReadPngText(D, Data, (int)Length, Result, true);
                        break;

                    case "iTXt":
                        ReadPngInternationalText(D, Data, (int)Length, Result);
                        break;
                }

                Position += 12 + (int)Length;
            }

            if (!Ihdr || (Result.Width == 0) || (Result.Height == 0))
                return false;

            Result.Correct = true;
            Info = Result;
            return true;

            static void ReadPngText(byte[] Data, int Offset, int Length, ImageInfo Target, bool Compressed)
            {
                var KeyEnd = Offset;
                var End = Offset + Length;
                while ((KeyEnd < End) && (Data[KeyEnd] != 0))
                    KeyEnd++;
                if (KeyEnd >= End)
                    return;
                var Key = Encoding.ASCII.GetString(Data, Offset, KeyEnd - Offset);
                var Value = "";
                if (Compressed)
                {
                    if (KeyEnd + 2 > End)
                        return;
                    try
                    {
                        using var Input = new MemoryStream(Data, KeyEnd + 2, End - KeyEnd - 2, false);
                        using var Z = new ZLibStream(Input, CompressionMode.Decompress);
                        using var Output = new MemoryStream();
                        Z.CopyTo(Output);
                        Value = Encoding.UTF8.GetString(Output.ToArray());
                    }
                    catch { Value = "<compressed>"; }
                }
                else
                    Value = Encoding.UTF8.GetString(Data, KeyEnd + 1, End - KeyEnd - 1);
                Target.Text[Key] = Value;
                if (Key.Equals("Comment", StringComparison.OrdinalIgnoreCase))
                    Target.Comment = Value;
            }

            static void ReadPngInternationalText(byte[] Data, int Offset, int Length, ImageInfo Target)
            {
                var End = Offset + Length;
                var KeyEnd = Offset;
                while ((KeyEnd < End) && (Data[KeyEnd] != 0))
                    KeyEnd++;
                if (KeyEnd + 3 > End)
                    return;
                var Key = Encoding.ASCII.GetString(Data, Offset, KeyEnd - Offset);
                var Compressed = Data[KeyEnd + 1] != 0;
                var Pos = KeyEnd + 3;
                if (Pos >= End)
                    return;
                while ((Pos < End) && (Data[Pos] != 0)) Pos++;
                Pos++;
                if (Pos >= End)
                    return;
                var Value = Encoding.UTF8.GetString(Data, Pos, End - Pos);
                if (Compressed)
                    Value = "<compressed>";
                Target.Text[Key] = Value;
            }
        }

        public static bool TryGif(byte[] D, out ImageInfo Info)
        {
            Info = null;
            if ((D.Length < 13) || (Encoding.ASCII.GetString(D, 0, 3) != "GIF"))
                return false;

            var Result = New("GIF", "image/gif", "LZW");
            Result.Width = ReadLe16(D, 6);
            Result.Height = ReadLe16(D, 8);
            Result.BitDepth = (D[10] & 7) + 1;
            Result.Color = "Palette";
            Result.Frames = 0;

            var Position = 13;
            if ((D[10] & 0x80) != 0)
                Position += 3 * (1 << ((D[10] & 7) + 1));

            var HasGce = false;
            while (Position < D.Length)
            {
                var Block = D[Position++];
                if (Block == 0x3B)
                    break;
                if (Block == 0x21)
                {
                    if (Position >= D.Length)
                        break;
                    var Label = D[Position++];
                    if (Label == 0xF9 && Position + 6 <= D.Length)
                    {
                        HasGce = true;
                        if ((D[Position + 1] & 1) != 0)
                            Result.HasAlpha = true;
                    }
                    SkipGifBlocks(D, ref Position);
                }
                else if (Block == 0x2C)
                {
                    if (Position + 9 > D.Length)
                        break;
                    Result.Frames++;
                    Position += 9;
                    var Packed = D[Position - 1];
                    if ((Packed & 0x80) != 0)
                        Position += 3 * (1 << ((Packed & 7) + 1));
                    if (Position >= D.Length)
                        break;
                    Position++; // LZW minimum code size
                    SkipGifBlocks(D, ref Position);
                }
                else
                    break;
            }

            if ((Result.Width == 0) || (Result.Height == 0) || (Result.Frames == 0) || !HasGce)
                Result.Frames = Math.Max(1, Result.Frames);

            Result.Correct = true;
            Info = Result;
            return true;

            static void SkipGifBlocks(byte[] Data, ref int Pos)
            {
                while (Pos < Data.Length)
                {
                    var Size = Data[Pos++];
                    if (Size == 0)
                        return;
                    Pos += Size;
                }
            }
        }

        public static bool TryBmp(byte[] D, out ImageInfo Info)
        {
            Info = null;
            if ((D.Length < 30) || (D[0] != 'B') || (D[1] != 'M'))
                return false;

            var DibSize = ReadLe32(D, 14);
            if ((DibSize < 12) || (14L + DibSize > D.Length))
                return false;

            var Result = New("BMP", "image/bmp", "None");
            if (DibSize == 12)
            {
                Result.Width = ReadLe16(D, 18);
                Result.Height = ReadLe16(D, 20);
                Result.BitDepth = ReadLe16(D, 24);
            }
            else
            {
                var Width = (int)ReadLe32(D, 18);
                var Height = (int)ReadLe32(D, 22);
                Result.Width = (uint)Math.Abs(Width);
                Result.Height = (uint)Math.Abs(Height);
                Result.BitDepth = ReadLe16(D, 28);
                var Compression = ReadLe32(D, 30);
                Result.Compression = Compression == 0 ? "None" : Compression == 1 ? "RLE8" :
                    Compression == 2 ? "RLE4" : Compression == 3 ? "Bitfields" :
                    Compression == 4 ? "JPEG" : Compression == 5 ? "PNG" : "0x" + Compression.ToString("x");
            }
            Result.Color = Result.BitDepth <= 8 ? "Palette" : Result.BitDepth == 32 ? "BGRA" : "BGR";
            Result.HasAlpha = Result.BitDepth == 32;

            if ((Result.Width == 0) || (Result.Height == 0))
                return false;

            Result.Correct = true;
            Info = Result;
            return true;
        }

        public static bool TryTiff(byte[] D, out ImageInfo Info)
        {
            Info = null;
            if ((D.Length < 8) ||
                !((D[0] == 'I' && D[1] == 'I' && D[2] == 42 && D[3] == 0) ||
                  (D[0] == 'M' && D[1] == 'M' && D[2] == 0 && D[3] == 42)))
                return false;

            var Result = New("TIFF", "image/tiff", "None");
            if (!TiffReader.Fill(D, Result))
                return false;

            if ((Result.Width == 0) || (Result.Height == 0))
                return false;

            Result.HasExif = true;
            Result.Correct = true;
            Info = Result;
            return true;
        }

        public static bool TryWebP(byte[] D, out ImageInfo Info)
        {
            Info = null;
            if ((D.Length < 12) || (Encoding.ASCII.GetString(D, 0, 4) != "RIFF") ||
                (Encoding.ASCII.GetString(D, 8, 4) != "WEBP"))
                return false;

            var Result = New("WebP", "image/webp", "");
            Result.BitDepth = 8;
            var AnimationFrames = 0;
            var Position = 12;
            while (Position + 8 <= D.Length)
            {
                var Type = Encoding.ASCII.GetString(D, Position, 4);
                var Size = ReadLe32(D, Position + 4);
                if ((long)Position + 8 + Size > D.Length)
                    break;
                var Data = Position + 8;

                switch (Type)
                {
                    case "VP8 ":
                        if (Size >= 10)
                        {
                            var W = ReadLe16(D, Data + 6) & 0x3FFF;
                            var H = ReadLe16(D, Data + 8) & 0x3FFF;
                            if (W > 0 && H > 0)
                            {
                                Result.Width = (uint)W;
                                Result.Height = (uint)H;
                            }
                            Result.Compression = "VP8";
                        }
                        break;

                    case "VP8L":
                        if (Size >= 5)
                        {
                            var Bits = ReadLe32(D, Data + 1);
                            Result.Width = (Bits & 0x3FFF) + 1;
                            Result.Height = ((Bits >> 14) & 0x3FFF) + 1;
                            Result.HasAlpha = ((Bits >> 28) & 1) != 0;
                            Result.Compression = "VP8L";
                        }
                        break;

                    case "VP8X":
                        if (Size >= 10)
                        {
                            Result.Width = ReadLe24(D, Data + 4) + 1;
                            Result.Height = ReadLe24(D, Data + 7) + 1;
                            Result.HasAlpha = (D[Data] & 0x10) != 0;
                            Result.Compression = "VP8X";
                        }
                        break;

                    case "ANMF":
                        AnimationFrames++;
                        break;

                    case "EXIF":
                        var Tiff = new byte[Size];
                        Buffer.BlockCopy(D, Data, Tiff, 0, (int)Size);
                        if (TiffReader.Fill(Tiff, Result))
                            Result.HasExif = true;
                        break;

                    case "ICCP":
                        Result.HasIcc = true;
                        break;

                    case "XMP ":
                        Result.HasXmp = true;
                        break;
                }

                Position += 8 + (int)Size + (int)(Size & 1);
            }

            if ((Result.Width == 0) || (Result.Height == 0))
                return false;

            if (AnimationFrames > 0)
                Result.Frames = AnimationFrames;

            Result.Correct = true;
            Info = Result;
            return true;
        }

        public static bool TryHeif(byte[] D, out ImageInfo Info)
        {
            Info = null;
            if ((D.Length < 12) || (Encoding.ASCII.GetString(D, 4, 4) != "ftyp"))
                return false;

            var Brand = Encoding.ASCII.GetString(D, 8, 4);
            var IsAvif = Brand == "avif" || Brand == "avis";
            var IsHeif = Brand == "heic" || Brand == "heix" || Brand == "mif1" || Brand == "msf1" ||
                         Brand == "hevc" || Brand == "hevx";
            if (!IsAvif && !IsHeif)
                return false;

            var Result = New(IsAvif ? "AVIF" : "HEIF", IsAvif ? "image/avif" : "image/heif",
                IsAvif ? "AV1" : "HEVC");
            Result.Brand = Brand;
            Result.Color = "YCbCr";

            var Meta = FindBox(D, 0, D.Length, "meta");
            if (Meta != null)
            {
                ReadMetaBox(D, Meta.Value.Offset + 4, Meta.Value.Offset + Meta.Value.Size, Result);
            }

            if (Result.Width == 0 || Result.Height == 0)
            {
                // Some minimal files still carry ispe outside meta; scan the
                // box tree tolerantly (meta/iprp/ipco -> ispe).
                var Ispe = FindBoxRecursive(D, 0, D.Length, "ispe", 0);
                if (Ispe != null && Ispe.Value.Size >= 20)
                {
                    Result.Width = ReadBe32(D, Ispe.Value.Offset + 12);
                    Result.Height = ReadBe32(D, Ispe.Value.Offset + 16);
                }
            }

            Result.Correct = true;
            Info = Result;
            return true;

            static void ReadMetaBox(byte[] Data, int Start, int End, ImageInfo Target)
            {
                if (Start < 0 || End > Data.Length || Start >= End)
                    return;

                var Position = Start;
                while (Position + 8 <= End)
                {
                    var Size = ReadBe32(Data, Position);
                    var Header = 8;
                    if (Size == 1)
                    {
                        if (Position + 16 > End) break;
                        var Large = ReadBe64(Data, Position + 8);
                        if (Large > Int32.MaxValue) break;
                        Size = (uint)Large;
                        Header = 16;
                    }
                    if ((Size < Header) || (Position + Size > End))
                        break;

                    var Type = Encoding.ASCII.GetString(Data, Position + 4, 4);
                    var DataStart = Position + Header;
                    var DataEnd = Position + (int)Size;
                    switch (Type)
                    {
                        case "iprp":
                        case "ipco":
                            ReadMetaBox(Data, DataStart, DataEnd, Target);
                            break;
                        case "ispe":
                            if (DataEnd - DataStart >= 12)
                            {
                                var W = ReadBe32(Data, DataStart + 4);
                                var H = ReadBe32(Data, DataStart + 8);
                                if ((ulong)W * H > (ulong)Target.Width * Target.Height)
                                {
                                    Target.Width = W;
                                    Target.Height = H;
                                }
                            }
                            break;
                        case "pixi":
                            if (DataEnd - DataStart >= 6)
                                Target.BitDepth = Data[DataStart + 5];
                            break;
                        case "infe":
                            var Text = Encoding.ASCII.GetString(Data, DataStart, DataEnd - DataStart);
                            if (Text.Contains("Exif", StringComparison.Ordinal))
                                Target.HasExif = true;
                            if (Text.Contains("mime", StringComparison.Ordinal))
                                Target.HasXmp = true;
                            break;
                    }

                    Position += (int)Size;
                }
            }

            static Box? FindBox(byte[] Data, int Start, int End, string Name)
            {
                var Position = Start;
                while (Position + 8 <= End)
                {
                    var Size = ReadBe32(Data, Position);
                    var Header = 8;
                    if (Size == 1)
                    {
                        if (Position + 16 > End) return null;
                        var Large = ReadBe64(Data, Position + 8);
                        if (Large > Int32.MaxValue) return null;
                        Size = (uint)Large;
                        Header = 16;
                    }
                    if ((Size < Header) || (Position + Size > End))
                        return null;

                    var Type = Encoding.ASCII.GetString(Data, Position + 4, 4);
                    if (Type == Name)
                        return new Box(Position, (int)Size);
                    Position += (int)Size;
                }
                return null;
            }

            static Box? FindBoxRecursive(byte[] Data, int Start, int End, string Name, int Depth)
            {
                if (Depth > 8)
                    return null;

                var Position = Start;
                while (Position + 8 <= End)
                {
                    var Size = ReadBe32(Data, Position);
                    var Header = 8;
                    if (Size == 1)
                    {
                        if (Position + 16 > End) return null;
                        var Large = ReadBe64(Data, Position + 8);
                        if (Large > Int32.MaxValue) return null;
                        Size = (uint)Large;
                        Header = 16;
                    }
                    if ((Size < Header) || (Position + Size > End))
                        return null;

                    var Type = Encoding.ASCII.GetString(Data, Position + 4, 4);
                    if (Type == Name)
                        return new Box(Position, (int)Size);

                    if ((Type == "meta") || (Type == "iprp") || (Type == "ipco") ||
                        (Type == "iinf") || (Type == "iref"))
                    {
                        var NestedStart = Position + Header + (Type == "meta" ? 4 : 0);
                        var Found = FindBoxRecursive(Data, NestedStart, Position + (int)Size, Name, Depth + 1);
                        if (Found != null)
                            return Found;
                    }

                    Position += (int)Size;
                }
                return null;
            }
        }

        private struct Box
        {
            public readonly int Offset;
            public readonly int Size;
            public Box(int Offset, int Size)
            {
                this.Offset = Offset;
                this.Size = Size;
            }
        }

        private static ImageInfo New(string Format, string Mime, string Compression) =>
            new ImageInfo { Format = Format, Mime = Mime, Compression = Compression };

        private static string Ascii(byte[] D, int Offset, int Length)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + Length, D.Length);
            while (End < Limit && D[End] != 0)
                End++;
            return Encoding.UTF8.GetString(D, Offset, End - Offset).Trim();
        }

        private static ushort ReadLe16(byte[] D, long Offset) =>
            (ushort)(D[Offset] | (D[Offset + 1] << 8));

        private static uint ReadLe24(byte[] D, long Offset) =>
            (uint)(D[Offset] | (D[Offset + 1] << 8) | (D[Offset + 2] << 16));

        private static uint ReadLe32(byte[] D, long Offset) =>
            (uint)(D[Offset] | (D[Offset + 1] << 8) | (D[Offset + 2] << 16) | (D[Offset + 3] << 24));

        private static uint ReadBe32(byte[] D, long Offset) =>
            ((uint)D[Offset] << 24) | ((uint)D[Offset + 1] << 16) | ((uint)D[Offset + 2] << 8) | D[Offset + 3];

        private static ulong ReadBe64(byte[] D, long Offset) =>
            ((ulong)ReadBe32(D, Offset) << 32) | ReadBe32(D, Offset + 4);

        internal static class TiffReader
        {
            private static readonly object ParseLock = new object();
            private static byte[] Data;
            private static bool Little;

            public static bool Fill(byte[] Tiff, ImageInfo Info)
            {
                lock (ParseLock)
                    return FillLocked(Tiff, Info);
            }

            private static bool FillLocked(byte[] Tiff, ImageInfo Info)
            {
                if ((Tiff == null) || (Tiff.Length < 8))
                    return false;

                Data = Tiff;
                Little = (Tiff[0] == 'I') && (Tiff[1] == 'I');
                if (!Little && !((Tiff[0] == 'M') && (Tiff[1] == 'M')))
                    return false;
                if (Read16(2) != 42)
                    return false;

                var Ifd = Read32(4);
                if (Ifd >= Tiff.Length)
                    return false;

                try
                {
                    ReadIfd((int)Ifd, Info, 0);
                    return true;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    Data = null;
                }
            }

            private static void ReadIfd(int Offset, ImageInfo Info, int Depth)
            {
                if ((Depth > 3) || (Offset < 0) || (Offset + 2 > Data.Length))
                    return;

                var Count = Read16(Offset);
                if (Count > 4096)
                    return;

                var Position = Offset + 2;
                for (var I = 0; I < Count; I++)
                {
                    if (Position + 12 > Data.Length)
                        return;

                    var Tag = Read16(Position);
                    var Type = Read16(Position + 2);
                    var Number = Read32(Position + 4);
                    var Size = TypeSize(Type) * (long)Number;
                    if ((Size < 0) || (Size > Data.Length))
                        return;

                    var ValueOffset = Size <= 4 ? Position + 8 : (int)Read32(Position + 8);
                    if ((ValueOffset < 0) || (ValueOffset + Size > Data.Length))
                    {
                        Position += 12;
                        continue;
                    }

                    switch (Tag)
                    {
                        case 0x010F: Info.Make = AsciiValue(ValueOffset, (int)Number); break;
                        case 0x0110: Info.Model = AsciiValue(ValueOffset, (int)Number); break;
                        case 0x0112: Info.Orientation = (int)ReadNumber(ValueOffset, Type, 0); break;
                        case 0x0131: Info.Software = AsciiValue(ValueOffset, (int)Number); break;
                        case 0x0132: Info.DateTime = AsciiValue(ValueOffset, (int)Number); break;
                        case 0x010E: Info.Comment = AsciiValue(ValueOffset, (int)Number); break;
                        case 0x0100: if (Info.Width == 0) Info.Width = (uint)ReadNumber(ValueOffset, Type, 0); break;
                        case 0x0101: if (Info.Height == 0) Info.Height = (uint)ReadNumber(ValueOffset, Type, 0); break;
                        case 0x0102:
                            if (Info.BitDepth == 0) Info.BitDepth = (int)ReadNumber(ValueOffset, Type, 0);
                            break;
                        case 0x0103:
                            if (String.IsNullOrEmpty(Info.Compression) || Info.Compression == "None")
                                Info.Compression = CompressionName((uint)ReadNumber(ValueOffset, Type, 0));
                            break;
                        case 0x0106:
                            if (Info.Format == "TIFF" && String.IsNullOrEmpty(Info.Color))
                                Info.Color = PhotometricName((uint)ReadNumber(ValueOffset, Type, 0));
                            break;
                        case 0x8769:
                            ReadIfd((int)ReadNumber(ValueOffset, Type, 0), Info, Depth + 1);
                            break;
                        case 0x8825:
                            ReadGps((int)ReadNumber(ValueOffset, Type, 0), Info);
                            break;
                        case 0x829A: Info.ExposureTime = Rational(ValueOffset, Type); break;
                        case 0x829D: Info.FNumber = Rational(ValueOffset, Type); break;
                        case 0x8827: Info.Iso = ReadNumber(ValueOffset, Type, 0); break;
                        case 0x9003: Info.DateTimeOriginal = AsciiValue(ValueOffset, (int)Number); break;
                        case 0xA434: Info.Lens = AsciiValue(ValueOffset, (int)Number); break;
                        case 0x920A: Info.FocalLength = Rational(ValueOffset, Type); break;
                    }

                    Position += 12;
                }
            }

            private static void ReadGps(int Offset, ImageInfo Info)
            {
                if ((Offset < 0) || (Offset + 2 > Data.Length))
                    return;

                var Count = Read16(Offset);
                if (Count > 512)
                    return;
                var Position = Offset + 2;
                string LatRef = null;
                string LonRef = null;
                double? Lat = null;
                double? Lon = null;

                for (var I = 0; I < Count; I++)
                {
                    if (Position + 12 > Data.Length)
                        break;
                    var Tag = Read16(Position);
                    var Type = Read16(Position + 2);
                    var Number = Read32(Position + 4);
                    var Size = TypeSize(Type) * (long)Number;
                    if ((Size < 0) || (Size > Data.Length))
                        break;
                    var ValueOffset = Size <= 4 ? Position + 8 : (int)Read32(Position + 8);
                    if ((ValueOffset < 0) || (ValueOffset + Size > Data.Length))
                    {
                        Position += 12;
                        continue;
                    }

                    switch (Tag)
                    {
                        case 1: LatRef = AsciiValue(ValueOffset, (int)Number); break;
                        case 2: Lat = Dms(ValueOffset, Type, Number); break;
                        case 3: LonRef = AsciiValue(ValueOffset, (int)Number); break;
                        case 4: Lon = Dms(ValueOffset, Type, Number); break;
                    }
                    Position += 12;
                }

                if (Lat.HasValue)
                    Info.GpsLatitude = LatRef == "S" ? -Lat.Value : Lat.Value;
                if (Lon.HasValue)
                    Info.GpsLongitude = LonRef == "W" ? -Lon.Value : Lon.Value;
            }

            private static double? Dms(int Offset, int Type, uint Count)
            {
                if ((Type != 5) || (Count < 3))
                    return null;
                var D = RationalAt(Offset, 0) ?? 0;
                var M = RationalAt(Offset, 8) ?? 0;
                var S = RationalAt(Offset, 16) ?? 0;
                return D + M / 60.0 + S / 3600.0;
            }

            private static double? Rational(int Offset, int Type) =>
                (Type == 5) || (Type == 10) ? RationalAt(Offset, 0) : null;

            private static double? RationalAt(int Offset, int Add)
            {
                if (Offset + Add + 8 > Data.Length)
                    return null;
                var N = Read32(Offset + Add);
                var D = Read32(Offset + Add + 4);
                return D == 0 ? null : (double)N / D;
            }

            private static double ReadNumber(int Offset, int Type, int Index)
            {
                try
                {
                    return Type switch
                    {
                        1 => Data[Offset + Index],
                        3 => Read16(Offset + Index * 2),
                        4 => Read32(Offset + Index * 4),
                        6 => (sbyte)Data[Offset + Index],
                        8 => (short)Read16(Offset + Index * 2),
                        9 => (int)Read32(Offset + Index * 4),
                        _ => 0
                    };
                }
                catch { return 0; }
            }

            private static string AsciiValue(int Offset, int Length)
            {
                if ((Length <= 0) || (Offset < 0) || (Offset + Length > Data.Length))
                    return null;
                var End = Offset;
                var Limit = Offset + Length;
                while ((End < Limit) && (Data[End] != 0))
                    End++;
                return Encoding.UTF8.GetString(Data, Offset, End - Offset).Trim();
            }

            private static int TypeSize(int Type) => Type switch
            {
                1 or 2 or 6 or 7 => 1,
                3 or 8 => 2,
                4 or 9 or 11 => 4,
                5 or 10 or 12 => 8,
                _ => 1
            };

            private static ushort Read16(int Offset)
            {
                var A = Data[Offset];
                var B = Data[Offset + 1];
                return (ushort)(Little ? (A | (B << 8)) : ((A << 8) | B));
            }

            private static uint Read32(int Offset)
            {
                if (Little)
                    return (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
                return ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) | ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
            }

            private static string CompressionName(uint Value) => Value switch
            {
                1 => "None",
                2 => "CCITT RLE",
                3 => "CCITT G3",
                4 => "CCITT G4",
                5 => "LZW",
                6 => "JPEG",
                7 => "Deflate",
                8 => "Deflate",
                32773 => "PackBits",
                _ => "0x" + Value.ToString("x")
            };

            private static string PhotometricName(uint Value) => Value switch
            {
                0 => "WhiteIsZero",
                1 => "BlackIsZero",
                2 => "RGB",
                3 => "Palette",
                5 => "CMYK",
                6 => "YCbCr",
                _ => "0x" + Value.ToString("x")
            };
        }
    }
}
