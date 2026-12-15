using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Nokia / FIH `.nb0` firmware (Nokia Android update files).
    ///
    /// Little-endian, no magic:
    ///   u32 count
    ///   count × 64-byte entries:
    ///     u32 lo_offset, u32 lo_size, u32 hi_offset, u32 hi_size, char name[48]
    ///
    /// Data offset = 4 + count * 64 + (hi_offset &lt;&lt; 32 | lo_offset), size =
    /// (hi_size &lt;&lt; 32 | lo_size). The last entry must end exactly at the end of
    /// the file (the only reliable self-check for this header-less format).
    ///
    /// Spec: HemanthJabalpuri/nb0-unpack `ksy/nb0.ksy` (CC0), nb0parser.cpp.
    /// </summary>
    public sealed class Nb0Image
    {
        public const int EntrySize = 64;
        public const int NameSize = 48;
        public const int MaxEntries = 256;
        public const long MaxSize = 8L * 1024 * 1024 * 1024;

        public sealed class Entry
        {
            public string Name;
            public long Offset;
            public long Size;
        }

        public readonly bool Correct;
        public readonly uint Count;
        public readonly Entry[] Entries;

        private Nb0Image(uint Count, Entry[] Entries)
        {
            this.Count = Count;
            this.Entries = Entries;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static Nb0Image TryParse(byte[] Data, long TotalLength = -1)
        {
            if (TotalLength < 0)
                TotalLength = (Data == null) ? 0 : Data.Length;
            if ((Data == null) || (Data.Length < EntrySize + 4) || (TotalLength > MaxSize))
                return null;

            var Count = ReadU32(Data, 0);
            if ((Count == 0) || (Count > MaxEntries))
                return null;

            var TableEnd = 4L + (long)Count * EntrySize;
            if (TableEnd > Data.Length)
                return null;

            var Entries = new List<Entry>();
            long PreviousEnd = TableEnd;

            for (var I = 0; I < Count; I++)
            {
                var Base = (int)(4 + I * EntrySize);
                var LoOffset = ReadU32(Data, Base);
                var LoSize = ReadU32(Data, Base + 4);
                var HiOffset = ReadU32(Data, Base + 8);
                var HiSize = ReadU32(Data, Base + 12);
                var Name = ReadName(Data, Base + 16);

                if (!IsPrintable(Name))
                    return null;

                var Offset = TableEnd + ((long)HiOffset << 32) + LoOffset;
                var Size = ((long)HiSize << 32) + LoSize;

                if ((Size <= 0) || (Offset < TableEnd) || (Offset + Size > TotalLength))
                    return null;
                if (Offset < PreviousEnd)
                    return null;

                Entries.Add(new Entry { Name = Name, Offset = Offset, Size = Size });
                PreviousEnd = Offset + Size;
            }

            // The format has no magic: the only reliable check is that the last
            // entry ends exactly at the end of the file.
            if (PreviousEnd != TotalLength)
                return null;

            return new Nb0Image(Count, Entries.ToArray());
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var End = Offset;
            var Limit = Math.Min(Data.Length, Offset + NameSize);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static bool IsPrintable(string Value)
        {
            if (String.IsNullOrEmpty(Value))
                return false;
            foreach (var Symbol in Value)
                if ((Symbol < 0x20) || (Symbol > 0x7E))
                    return false;
            return true;
        }

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
