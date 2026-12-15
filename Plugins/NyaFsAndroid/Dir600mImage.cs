using SevenZip.Compression.LZMA;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// D-Link DIR-600M firmware container: 0x47-byte header ("DIR600M", date,
    /// "router.img") followed by consecutive LZMA-alone web-UI streams.
    /// </summary>
    public sealed class Dir600mImage
    {
        public const int MagicSize = 7;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("DIR600M");
        private static readonly byte[] LzmaMagic = { 0x5D, 0x00, 0x00, 0x80, 0x00 };

        public sealed class Stream
        {
            public int Index;
            public long Offset;
            public long CompressedSize;
            public long DecompressedSize;
            public byte[] Content;
        }

        public readonly bool Correct;
        public readonly string Date;
        public readonly string Name;
        public readonly int HeaderSize;
        public readonly Stream[] Streams;

        private Dir600mImage(string Date, string Name, int HeaderSize, Stream[] Streams)
        {
            this.Date = Date;
            this.Name = Name;
            this.HeaderSize = HeaderSize;
            this.Streams = Streams;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static Dir600mImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 0x47))
                return null;
            for (var I = 0; I < Magic.Length; I++)
                if (Data[I] != Magic[I])
                    return null;

            var Date = ReadString(Data, 0x1A);
            var NameOffset = 0x1A + Encoding.ASCII.GetByteCount(Date ?? "") + 1;
            var Name = (NameOffset < Data.Length) ? ReadString(Data, NameOffset) : null;

            var Start = FindMagic(Data, 0x40);
            if (Start < 0)
                return null;

            var Streams = new List<Stream>();
            var Position = Start;
            while ((Streams.Count < 256) && (Position + 13 <= Data.Length) &&
                   Match(Data, Position, LzmaMagic))
            {
                var OutSize = (long)ReadU64(Data, Position + 5);
                if ((OutSize <= 0) || (OutSize > 256L * 1024 * 1024))
                    break;

                byte[] Content;
                long Consumed;
                try
                {
                    var Next = FindMagic(Data, Position + 13);
                    var End = Next < 0 ? Data.Length : Next;
                    if (End <= Position + 13)
                        break;

                    var Decoder = new SevenZip.Compression.LZMA.Decoder();
                    var Properties = new byte[5];
                    Buffer.BlockCopy(Data, Position, Properties, 0, 5);
                    Decoder.SetDecoderProperties(Properties);
                    using var Input = new MemoryStream(Data, Position + 13, End - Position - 13, false);
                    using var Output = new MemoryStream((int)OutSize);
                    Decoder.Code(Input, Output, Input.Length, OutSize, null);
                    Content = Output.ToArray();
                    if (Content.Length != OutSize)
                        break;
                    Consumed = End - Position;
                }
                catch
                {
                    break;
                }

                if ((Consumed <= 13) || (Position + Consumed > Data.Length))
                    break;

                Streams.Add(new Stream
                {
                    Index = Streams.Count,
                    Offset = Position,
                    CompressedSize = Consumed,
                    DecompressedSize = OutSize,
                    Content = Content
                });
                Position += (int)Consumed;
            }

            if (Streams.Count == 0)
                return null;

            return new Dir600mImage(Date ?? "", Name ?? "", Start, Streams.ToArray());
        }

        private static string ReadString(byte[] Data, int Offset)
        {
            if ((Offset < 0) || (Offset >= Data.Length))
                return null;
            var End = Offset;
            while ((End < Data.Length) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static int FindMagic(byte[] Data, int Start)
        {
            for (var I = Start; I + LzmaMagic.Length <= Data.Length; I++)
                if (Match(Data, I, LzmaMagic))
                    return I;
            return -1;
        }

        private static bool Match(byte[] Data, int Offset, byte[] Magic)
        {
            if ((Offset < 0) || (Offset + Magic.Length > Data.Length))
                return false;
            for (var I = 0; I < Magic.Length; I++)
                if (Data[Offset + I] != Magic[I])
                    return false;
            return true;
        }

        private static ulong ReadU64(byte[] Data, int Offset) =>
            (ulong)Data[Offset] | ((ulong)Data[Offset + 1] << 8) | ((ulong)Data[Offset + 2] << 16) |
            ((ulong)Data[Offset + 3] << 24) | ((ulong)Data[Offset + 4] << 32) |
            ((ulong)Data[Offset + 5] << 40) | ((ulong)Data[Offset + 6] << 48) |
            ((ulong)Data[Offset + 7] << 56);
    }
}
