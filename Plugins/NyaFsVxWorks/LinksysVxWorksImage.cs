using NyaFs.ImageFormat;
using System;
using System.Text;

namespace NyaFsVxWorks
{
    /// <summary>
    /// Linksys VxWorks firmware image (WRT54G/GS v5-v6 "VxWorks Killer" and prep
    /// images): 0x200 header with up to 8 primary and 8 trailing file descriptors,
    /// big-endian fields and an endian-neutral 32-bit checksum.
    ///
    /// Reference: Jeremy Collake's wrt_vx_imgtool / imghdr.h (bitsum.com).
    /// Read-only.
    /// </summary>
    public sealed class LinksysVxWorksImage
    {
        public const int HeaderSize = 0x200;
        public const int DescriptorOffset = 0x1C0;
        public const int TrailingOffset = 0x180;
        public const int DescriptorCount = 8;

        public sealed class File
        {
            public readonly int Id;
            public readonly string Name;
            public readonly long Offset;
            public readonly long Size;
            public readonly bool Trailing;

            public File(int Id, string Name, long Offset, long Size, bool Trailing)
            {
                this.Id = Id;
                this.Name = Name;
                this.Offset = Offset;
                this.Size = Size;
                this.Trailing = Trailing;
            }
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly string CodePattern;
        public readonly string Model;
        public readonly string Vendor;
        public readonly int HeaderLength;
        public readonly uint Checksum;
        public readonly bool ChecksumValid;
        public readonly int Year;
        public readonly int Month;
        public readonly int Day;
        public readonly File[] Files;

        private LinksysVxWorksImage(ImageData Raw, string CodePattern, string Model, string Vendor,
            int HeaderLength, uint Checksum, bool ChecksumValid, int Year, int Month, int Day, File[] Files)
        {
            this.Raw = Raw;
            this.CodePattern = CodePattern;
            this.Model = Model;
            this.Vendor = Vendor;
            this.HeaderLength = HeaderLength;
            this.Checksum = Checksum;
            this.ChecksumValid = ChecksumValid;
            this.Year = Year;
            this.Month = Month;
            this.Day = Day;
            this.Files = Files;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static LinksysVxWorksImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            var Head = Data.ReadArray(0, HeaderSize);
            if (!Match(Head, 0x0E, "U2ND"))
                return null;

            var HeaderLength = ReadBe16(Head, 0x106);
            if ((HeaderLength < HeaderSize) || (HeaderLength > 0x1000))
                return null;

            var Model = ReadString(Head, 0x140, 0x20);
            var Vendor = ReadString(Head, 0x160, 0x20);
            if ((Model == null) || (Vendor == null))
                return null;

            var CodePattern = ReadString(Head, 0x00, 4, false);
            var Checksum = ReadBe32(Head, 0x108);

            var Files = new System.Collections.Generic.List<File>();
            long Offset = HeaderLength;
            var Used = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var I = 0; I < DescriptorCount; I++)
            {
                var Id = (int)ReadBe32(Head, DescriptorOffset + I * 8);
                var Size = ReadBe32(Head, DescriptorOffset + I * 8 + 4);
                if ((Id == 0) && (Size == 0))
                    continue;
                if ((Id <= 0) || (Size <= 0) || (Offset + Size > Data.Length))
                    return null;

                var Name = Unique(FileName(Id), Used);
                Files.Add(new File(Id, Name, Offset, Size, false));
                Offset += Size;
            }

            for (var I = 0; I < DescriptorCount; I++)
            {
                var Id = (int)ReadBe32(Head, TrailingOffset + I * 8);
                var Size = ReadBe32(Head, TrailingOffset + I * 8 + 4);
                if ((Id == 0) && (Size == 0))
                    continue;
                if ((Id <= 0) || (Size <= 0) || (Offset + Size > Data.Length))
                    return null;

                var Name = Unique("trailer_" + FileName(Id), Used);
                Files.Add(new File(Id, Name, Offset, Size, true));
                Offset += Size;
            }

            var ChecksumValid = ChecksumFile(Data, Checksum);

            return new LinksysVxWorksImage(Data, CodePattern, Model, Vendor, HeaderLength,
                Checksum, ChecksumValid, Head[0x08], Head[0x09], Head[0x0A], Files.ToArray());
        }

        private static bool ChecksumFile(ImageData Data, uint Stored)
        {
            try
            {
                var Bytes = Data.ReadArray(0, Data.Length);
                Bytes[0x108] = 0;
                Bytes[0x109] = 0;
                Bytes[0x10A] = 0;
                Bytes[0x10B] = 0;

                uint Sum = 0;
                var Limit = Bytes.Length / 4 * 4;
                for (var I = 0; I < Limit; I += 4)
                    Sum += ReadBe32(Bytes, I);

                return (~(Sum - 1)) == Stored;
            }
            catch
            {
                return false;
            }
        }

        private static string FileName(int Id)
        {
            switch (Id)
            {
                case 1: return "bootrom.bin";
                case 2: return "vxworks.bin";
                case 3: return "igwhtm.dat";
                case 6: return "langpak_en.dat";
                default: return "file_" + Id + ".bin";
            }
        }

        private static string Unique(string Name, System.Collections.Generic.HashSet<string> Used)
        {
            if (Used.Add(Name))
                return Name;

            var Base = Name;
            var N = 2;
            while (!Used.Add(Base + "." + N))
                N++;
            return Base + "." + N;
        }

        private static bool Match(byte[] Data, int Offset, string Text)
        {
            if (Offset + Text.Length > Data.Length)
                return false;
            for (var I = 0; I < Text.Length; I++)
                if (Data[Offset + I] != (byte)Text[I])
                    return false;
            return true;
        }

        private static string ReadString(byte[] Data, int Offset, int Length, bool RequireNulTerminated = true)
        {
            var End = Offset;
            var Limit = Offset + Length;
            while ((End < Limit) && (Data[End] != 0))
            {
                var B = Data[End];
                if ((B < 0x20) || (B > 0x7E))
                    return null;
                End++;
            }

            if ((End == Offset) || (RequireNulTerminated && (End == Limit)))
                return null;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
