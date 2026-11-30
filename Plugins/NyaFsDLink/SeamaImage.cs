using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// SEAMA ("(SEA)ttle i(MA)ge") firmware container used by D-Link and some
    /// OpenWrt factory images. A file may contain several records:
    ///   4  magic 5E A3 A4 17
    ///   2  reserved
    ///   2  metadata length (big-endian)
    ///   4  image length (big-endian)
    ///   16 MD5 (only when image length != 0)
    ///   n  metadata (text, NUL padded)
    ///   n  image
    /// </summary>
    public sealed class SeamaImage
    {
        private static readonly byte[] Magic = { 0x5E, 0xA3, 0xA4, 0x17 };

        public sealed class Record
        {
            public readonly string Metadata;
            public readonly byte[] Image;
            public readonly byte[] Md5;

            public Record(string Metadata, byte[] Image, byte[] Md5)
            {
                this.Metadata = Metadata;
                this.Image = Image;
                this.Md5 = Md5;
            }
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly Record[] Records;

        private SeamaImage(ImageData Raw, Record[] Records)
        {
            this.Raw = Raw;
            this.Records = Records;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static SeamaImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 12))
                return null;

            var Records = new List<Record>();
            long Position = 0;

            while (Position + 12 <= Data.Length)
            {
                var Header = Data.ReadArray(Position, 12);
                if (!Match(Header, 0, Magic))
                    break;

                var Md5 = (byte[])null;
                var MetadataLength = (int)((Header[6] << 8) | Header[7]);
                var ImageLength = (uint)((Header[8] << 24) | (Header[9] << 16) | (Header[10] << 8) | Header[11]);
                Position += 12;

                if (ImageLength != 0)
                {
                    if (Position + 16 > Data.Length)
                        return null;
                    Md5 = Data.ReadArray(Position, 16);
                    Position += 16;
                }

                if ((MetadataLength < 0) || (Position + MetadataLength + ImageLength > Data.Length))
                    return null;

                var Metadata = Data.ReadArray(Position, MetadataLength);
                Position += MetadataLength;

                var Image = (byte[])null;
                if (ImageLength != 0)
                {
                    Image = Data.ReadArray(Position, ImageLength);
                    Position += ImageLength;
                }

                Records.Add(new Record(TrimMetadata(Metadata), Image, Md5));
            }

            if (Records.Count == 0)
                return null;

            // Allow trailing padding after the last record, but not a partial header.
            return new SeamaImage(Data, Records.ToArray());
        }

        private static string TrimMetadata(byte[] Metadata)
        {
            var Parts = new System.Collections.Generic.List<string>();
            var Start = 0;

            for (var I = 0; I <= Metadata.Length; I++)
            {
                if ((I < Metadata.Length) && (Metadata[I] != 0))
                    continue;

                if (I > Start)
                {
                    var Text = Encoding.ASCII.GetString(Metadata, Start, I - Start).Trim();
                    if (Text.Length > 0)
                        Parts.Add(Text);
                }

                Start = I + 1;
            }

            return String.Join("; ", Parts);
        }

        private static bool Match(byte[] Data, int Offset, byte[] Needle)
        {
            if (Offset + Needle.Length > Data.Length)
                return false;
            for (var I = 0; I < Needle.Length; I++)
                if (Data[Offset + I] != Needle[I])
                    return false;
            return true;
        }
    }
}
