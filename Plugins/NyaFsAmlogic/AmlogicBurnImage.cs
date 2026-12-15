using NyaFs.ImageFormat;
using System;
using System.Text;

namespace NyaFsAmlogic
{
    /// <summary>
    /// Amlogic "SD burn" firmware image (`*.burn.img`, produced by the USB
    /// Burning Tool / `aml_sdc_burn`). Header at 0x00, then `item_count` records
    /// of 0x240 bytes starting at 0x40. Each item has two names (command and
    /// target), an offset and a size. `PARTITION boot/rootfs` payloads are
    /// usually Android sparse images; `resource` is an `AML_RES!` logo image.
    ///
    /// Observed on Armbian OneCloud (Amlogic S805) burn images. Read-only.
    /// </summary>
    public sealed class AmlogicBurnImage
    {
        public const uint Magic = 0xEDB1F006;
        public const uint EncryptedMagic = 0xFC7962A5;
        public const int HeaderSize = 0x40;
        public const int ItemRecordSize = 0x240;
        public const int MaxItems = 64;

        public sealed class Item
        {
            public readonly int Index;
            public readonly int Type;
            public readonly uint Flags;
            public readonly long Offset;
            public readonly long Size;
            public readonly string Command;
            public readonly string Target;
            public readonly long DataOffset;

            public Item(int Index, int Type, uint Flags, long Offset, long Size,
                string Command, string Target, long DataOffset)
            {
                this.Index = Index;
                this.Type = Type;
                this.Flags = Flags;
                this.Offset = Offset;
                this.Size = Size;
                this.Command = Command;
                this.Target = Target;
                this.DataOffset = DataOffset;
            }
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly uint Version;
        public readonly uint TotalSize;
        public readonly Item[] Items;

        private AmlogicBurnImage(ImageData Raw, uint Version, uint TotalSize, Item[] Items)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.TotalSize = TotalSize;
            this.Items = Items;
            Correct = true;
        }


        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static AmlogicBurnImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            var Header = Data.ReadArray(0, HeaderSize);
            var HeaderMagic = ReadLe32(Header, 0);
            if ((HeaderMagic != Magic) && (HeaderMagic != EncryptedMagic))
                return null;

            var Version = ReadLe32(Header, 4);
            var TotalSize = ReadLe32(Header, 12);
            var Count = (int)ReadLe32(Header, 24);

            if ((Version == 0) || (Count <= 0) || (Count > MaxItems))
                return null;

            var TableEnd = HeaderSize + (long)Count * ItemRecordSize;
            if (TableEnd > Data.Length)
                return null;
            if ((TotalSize != 0) && (TotalSize > Data.Length))
                return null;

            var Items = new Item[Count];
            for (var I = 0; I < Count; I++)
            {
                var Base = HeaderSize + I * ItemRecordSize;
                var Record = Data.ReadArray(Base, ItemRecordSize);

                var Type = (int)ReadLe32(Record, 0);
                var Flags = ReadLe32(Record, 4);
                var Offset = (long)ReadLe64(Record, 0x10);
                var Size = (long)ReadLe64(Record, 0x18);
                var Command = CStr(Record, 0x20, 0x20);
                var Target = CStr(Record, 0x120, 0x20);

                if ((Offset < TableEnd) || (Size < 0) || (Offset + Size > Data.Length))
                    return null;
                if ((Command.Length == 0) && (Target.Length == 0))
                    return null;

                Items[I] = new Item(I, Type, Flags, Offset, Size, Command, Target, Offset);
            }

            return new AmlogicBurnImage(Data, Version, TotalSize, Items);
        }

        public string ItemName(Item Item)
        {
            switch (Item.Command)
            {
                case "PARTITION":
                    return Item.Target.Length > 0 ? Item.Target : "part" + Item.Index;
                case "VERIFY":
                    return (Item.Target.Length > 0 ? Item.Target : "part" + Item.Index) + ".verify";
                case "ini":
                    return (Item.Target.Length > 0 ? Item.Target : "config") + ".ini";
                case "conf":
                    return (Item.Target.Length > 0 ? Item.Target : "config") + ".conf";
                default:
                    if (Item.Target.Length > 0)
                        return Item.Target;
                    return Item.Command.Length > 0 ? Item.Command : "item" + Item.Index;
            }
        }

        private static string CStr(byte[] Data, int Offset, int Size)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + Size, Data.Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset).Trim();
        }

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong ReadLe64(byte[] Data, int Offset) =>
            ReadLe32(Data, Offset) | ((ulong)ReadLe32(Data, Offset + 4) << 32);
    }
}
