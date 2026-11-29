using NyaFs.ImageFormat;
using System;
using System.Text;

namespace NyaFsAmlogic
{
    /// <summary>
    /// Amlogic resource image (`AML_RES!`) used for logos/bootup pictures
    /// (`logo.img`, and the `resource` item inside a burn image).
    ///
    /// Header: `u32 crc`, `u32 version`, `AML_RES!`, `u32 image_size`,
    /// `u32 item_count`, `u32 align`. Items are 64-byte uImage-like records:
    /// magic `0x27051956`, `u32 size`, `u32 data_offset`, `u8 index/type/comp`,
    /// name[32].
    /// </summary>
    public sealed class AmlogicResourceImage
    {
        public const int HeaderSize = 0x40;
        public const int ItemSize = 0x40;
        public const uint ItemMagic = 0x27051956;
        public const int MaxItems = 256;

        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("AML_RES!");

        public sealed class Item
        {
            public readonly int Index;
            public readonly uint Size;
            public readonly uint DataOffset;
            public readonly byte Type;
            public readonly byte Compression;
            public readonly string Name;
            public readonly long DataStart;

            public Item(int Index, uint Size, uint DataOffset, byte Type, byte Compression,
                string Name, long DataStart)
            {
                this.Index = Index;
                this.Size = Size;
                this.DataOffset = DataOffset;
                this.Type = Type;
                this.Compression = Compression;
                this.Name = Name;
                this.DataStart = DataStart;
            }
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly uint Version;
        public readonly uint ImageSize;
        public readonly uint ItemCount;
        public readonly uint Alignment;
        public readonly Item[] Items;

        private AmlogicResourceImage(ImageData Raw, uint Version, uint ImageSize,
            uint ItemCount, uint Alignment, Item[] Items)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.ImageSize = ImageSize;
            this.ItemCount = ItemCount;
            this.Alignment = Alignment;
            this.Items = Items;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static AmlogicResourceImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize + ItemSize))
                return null;

            var Header = Data.ReadArray(0, HeaderSize);
            if (!StartsWith(Header, 8, Magic))
                return null;

            var Version = ReadLe32(Header, 4);
            var ImageSize = ReadLe32(Header, 16);
            var Count = ReadLe32(Header, 20);
            var Alignment = ReadLe32(Header, 24);

            if ((Version == 0) || (Version > 2) || (Count == 0) || (Count > MaxItems))
                return null;
            if ((ImageSize < HeaderSize + (long)Count * ItemSize) || (ImageSize > Data.Length))
                return null;

            var Items = new Item[(int)Count];
            for (var I = 0; I < Items.Length; I++)
            {
                var Base = HeaderSize + I * ItemSize;
                var Record = Data.ReadArray(Base, ItemSize);
                if (ReadLe32(Record, 0) != ItemMagic)
                    return null;

                var Size = ReadLe32(Record, 8);
                var DataOffset = ReadLe32(Record, 12);
                var Type = Record[30];
                var Compression = Record[31];
                var Name = CStr(Record, 32, 32);

                if (DataOffset + (long)Size > ImageSize)
                    return null;
                if (Name.Length == 0)
                    return null;

                Items[I] = new Item(I, Size, DataOffset, Type, Compression, Name, DataOffset);
            }

            return new AmlogicResourceImage(Data, Version, ImageSize, Count, Alignment, Items);
        }

        private static string CStr(byte[] Data, int Offset, int Size)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + Size, Data.Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset).Trim();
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

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
