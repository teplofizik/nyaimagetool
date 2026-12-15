using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Qualcomm/LG bootloader image (`BOOTLDR!`) used by Nexus 5 and some LG
    /// devices. Little-endian header: magic[8], image count, payload offset,
    /// payload size, followed by a table of (name[64], size) entries.
    /// </summary>
    public sealed class BootldrImage
    {
        public const int HeaderSize = 20;
        public const int EntrySize = 68;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("BOOTLDR!");

        public sealed class Entry
        {
            public string Name;
            public uint Size;
            public long Offset;
        }

        public readonly bool Correct;
        public readonly uint NumImages;
        public readonly uint StartOffset;
        public readonly uint PayloadSize;
        public readonly Entry[] Entries;

        private readonly byte[] Data;

        private BootldrImage(byte[] Data, uint NumImages, uint StartOffset, uint PayloadSize, Entry[] Entries)
        {
            this.Data = Data;
            this.NumImages = NumImages;
            this.StartOffset = StartOffset;
            this.PayloadSize = PayloadSize;
            this.Entries = Entries;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static BootldrImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            for (var I = 0; I < Magic.Length; I++)
                if (Data[I] != Magic[I])
                    return null;

            var NumImages = ReadU32(Data, 8);
            var StartOffset = ReadU32(Data, 12);
            var PayloadSize = ReadU32(Data, 16);
            if ((NumImages == 0) || (NumImages > 128))
                return null;

            var TableEnd = HeaderSize + (long)NumImages * EntrySize;
            if ((StartOffset < TableEnd) || (StartOffset > Data.Length))
                return null;

            if ((PayloadSize != 0) && ((ulong)StartOffset + PayloadSize > (ulong)Data.Length))
                return null;

            var Entries = new List<Entry>();
            var Offset = (long)StartOffset;
            ulong Total = 0;
            for (var I = 0; I < NumImages; I++)
            {
                var Base = HeaderSize + I * EntrySize;
                var Name = ReadName(Data, Base);
                if (String.IsNullOrEmpty(Name))
                    return null;

                var Size = ReadU32(Data, Base + 64);
                if ((Size == 0) || (Offset + Size > Data.Length))
                    return null;

                Entries.Add(new Entry { Name = Name, Size = Size, Offset = Offset });
                Offset += Size;
                Total += Size;
            }

            if ((PayloadSize != 0) && (Total > PayloadSize))
                return null;

            return new BootldrImage(Data, NumImages, StartOffset, PayloadSize, Entries.ToArray());
        }

        public byte[] GetContent(Entry Entry)
        {
            if ((Entry == null) || (Entry.Offset < 0) || (Entry.Offset + Entry.Size > Data.Length))
                return null;

            var Result = new byte[Entry.Size];
            Buffer.BlockCopy(Data, (int)Entry.Offset, Result, 0, (int)Entry.Size);
            return Result;
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var End = Offset;
            while ((End < Offset + 64) && (Data[End] != 0))
                End++;

            for (var I = Offset; I < End; I++)
                if ((Data[I] < 0x20) || (Data[I] > 0x7E))
                    return null;

            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static uint ReadU32(byte[] Data, long Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
