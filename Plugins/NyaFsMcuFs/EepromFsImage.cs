using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsMcuFs
{
    /// <summary>
    /// slviajero/EepromFS — a very small slot-based filesystem for AT24C-style
    /// EEPROMs (Arduino/ESP/RP2040).
    ///
    ///   0x00  'E', u8 slot count, 2 reserved bytes
    ///   0x04  slot 1: name[12], reserved, u16 size, reserved, reserved,
    ///                  data (max slot_size - 17)
    ///         slot 2 ... slot N
    ///
    /// Slots are equal-sized: slot_size = (image_size - 4) / slot_count.
    /// No directories, no CRC, one root; names up to 12 bytes. Read/write.
    /// </summary>
    public sealed class EepromFsImage
    {
        public const byte Magic = (byte)'E';
        public const int HeaderSize = 4;
        public const int NameLength = 12;
        public const int FileHeaderSize = 17;
        public const int MaxNameLength = 12;
        public const int MaxSlots = 255;
        public const long MaxSize = 1024L * 1024;

        public sealed class FileEntry
        {
            public string Name;
            public byte[] Content;
            public int Slot;
            public int Offset;
            public int MaxSize;
        }

        public readonly byte[] Data;
        public readonly int Slots;
        public readonly int SlotSize;
        public readonly FileEntry[] Files;
        public readonly bool Complete;

        private EepromFsImage(byte[] Data, int Slots, int SlotSize, FileEntry[] Files, bool Complete)
        {
            this.Data = Data;
            this.Slots = Slots;
            this.SlotSize = SlotSize;
            this.Files = Files;
            this.Complete = Complete;
        }

        public long TotalSize => Data.Length;
        public int MaxFileSize => Math.Max(0, SlotSize - FileHeaderSize);

        /// <summary>
        /// The reference library probes a 32 KiB EEPROM as 32767 bytes
        /// (it tests byte 32766), so the last byte of a 32768-byte dump is
        /// not part of the slot geometry.
        /// </summary>
        public static int StorageSizeFor(int Size) => (Size == 32768) ? 32767 : Size;

        public static bool Detect(byte[] Data)
        {
            var Image = TryParse(Data);
            if (Image == null)
                return false;

            // format() zeroes the two header bytes after the magic and every
            // slot's reserved bytes. Firmware blocks that merely start with 'E'
            // and contain printable strings do not satisfy this.
            if ((Data[2] != 0) || (Data[3] != 0))
                return false;

            for (var Slot = 0; Slot < Image.Slots; Slot++)
            {
                var Offset = HeaderSize + (Slot * Image.SlotSize);
                if ((Data[Offset + 12] != 0) || (Data[Offset + 15] != 0))
                    return false;
            }

            return true;
        }

        public static EepromFsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length <= HeaderSize + FileHeaderSize) || (Data.Length > MaxSize))
                return null;

            if (Data[0] != Magic)
                return null;

            var Slots = Data[1];
            if ((Slots < 1) || (Slots > MaxSlots))
                return null;

            var SlotSize = (StorageSizeFor(Data.Length) - HeaderSize) / Slots;
            if (SlotSize <= FileHeaderSize)
                return null;

            var Files = new List<FileEntry>();
            var Complete = true;
            var HasName = false;

            for (var I = 1; I <= Slots; I++)
            {
                var Offset = HeaderSize + ((I - 1) * SlotSize);
                var Name = ReadName(Data, Offset);
                if (Name == null)
                    continue;

                HasName = true;
                var Size = Data[Offset + 13] | (Data[Offset + 14] << 8);
                if (Size > SlotSize - FileHeaderSize)
                {
                    Complete = false;
                    Size = SlotSize - FileHeaderSize;
                }

                var Content = new byte[Size];
                Buffer.BlockCopy(Data, Offset + FileHeaderSize, Content, 0, Size);
                Files.Add(new FileEntry
                {
                    Name = Name,
                    Content = Content,
                    Slot = I,
                    Offset = Offset,
                    MaxSize = SlotSize - FileHeaderSize
                });
            }

            // A formatted-but-empty image is still valid; detection requires at
            // least one named slot to avoid matching arbitrary 'E' files.
            if (!HasName)
                return null;

            return new EepromFsImage(Data, Slots, SlotSize, Files.ToArray(), Complete);
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var End = Offset;
            var Limit = Offset + NameLength;
            while ((End < Limit) && (Data[End] != 0))
            {
                if ((Data[End] < 0x20) || (Data[End] > 0x7E))
                    return null;
                End++;
            }

            if (End == Offset)
                return null;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }
    }
}
