using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link FPKG archive:
    ///   "FPKG", unknown[4], header length (BE), unknown[4], name length (BE),
    ///   name (NUL padded)
    /// followed by file entries:
    ///   header length (BE), type (u16), unknown[2], data length (BE),
    ///   name (NUL padded), data.
    /// </summary>
    public sealed class FpkgImage
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("FPKG");

        public sealed class File
        {
            public readonly string Name;
            public readonly ushort Type;
            public readonly byte[] Data;

            public File(string Name, ushort Type, byte[] Data)
            {
                this.Name = Name;
                this.Type = Type;
                this.Data = Data;
            }
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly string Name;
        public readonly File[] Files;

        private FpkgImage(ImageData Raw, string Name, File[] Files)
        {
            this.Raw = Raw;
            this.Name = Name;
            this.Files = Files;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static FpkgImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 20))
                return null;

            var Header = Data.ReadArray(0, 12);
            if (!Match(Header, 0, Magic))
                return null;

            var HeaderLength = ReadBe32(Header, 8);
            if ((HeaderLength < 20) || (HeaderLength > Data.Length))
                return null;

            var HeaderBytes = Data.ReadArray(0, HeaderLength);
            var NameLength = ReadBe32(HeaderBytes, 16);
            if (16 + NameLength > HeaderLength)
                return null;

            var Name = ReadString(HeaderBytes, 20, (int)NameLength);
            if (Name == null)
                Name = "fpkg";

            var Files = new List<File>();
            long Position = HeaderLength;
            var Index = 0;

            while (Position < Data.Length)
            {
                if (Position + 12 > Data.Length)
                    return null;

                var EntryHeaderLength = ReadBe32(Data.ReadArray(Position, 4), 0);
                if ((EntryHeaderLength < 12) || (Position + EntryHeaderLength > Data.Length))
                    return null;

                var EntryHeader = Data.ReadArray(Position, EntryHeaderLength);
                var Type = (ushort)((EntryHeader[4] << 8) | EntryHeader[5]);
                var DataLength = ReadBe32(EntryHeader, 8);

                var FileNameLength = (int)EntryHeaderLength - 12;
                if (FileNameLength < 0)
                    return null;

                var FileName = ReadString(EntryHeader, 12, FileNameLength);
                if (String.IsNullOrEmpty(FileName))
                    FileName = "file_" + Index;

                Position += EntryHeaderLength;
                if (Position + DataLength > Data.Length)
                    return null;

                var Content = Data.ReadArray(Position, DataLength);
                Position += DataLength;

                Files.Add(new File(Unique(FileName, Files), Type, Content));
                Index++;
            }

            return new FpkgImage(Data, Name, Files.ToArray());
        }

        private static string Unique(string Name, List<File> Files)
        {
            var Base = Name;
            var N = 2;
            while (true)
            {
                var Used = false;
                foreach (var File in Files)
                    if (String.Equals(File.Name, Name, StringComparison.OrdinalIgnoreCase))
                    {
                        Used = true;
                        break;
                    }

                if (!Used)
                    return Name;

                Name = Base + "." + N;
                N++;
            }
        }

        private static string ReadString(byte[] Data, int Offset, int Length)
        {
            if ((Offset < 0) || (Length <= 0) || (Offset + Length > Data.Length))
                return null;

            var End = Offset;
            var Limit = Offset + Length;
            while ((End < Limit) && (Data[End] != 0))
                End++;

            if (End == Offset)
                return null;

            for (var I = Offset; I < End; I++)
                if ((Data[I] < 0x20) || (Data[I] > 0x7E))
                    return null;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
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

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
