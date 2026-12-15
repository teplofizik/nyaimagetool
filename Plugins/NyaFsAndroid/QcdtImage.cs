using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Qualcomm QCDT device-tree table (v1/v2/v3). Little-endian header:
    /// magic, version, entry count, then fixed-size device entries pointing at
    /// FDT blobs. Used by old MSM boot/dt images.
    /// </summary>
    public sealed class QcdtImage
    {
        public const int HeaderSize = 12;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("QCDT");
        private static readonly byte[] FdtMagic = { 0xD0, 0x0D, 0xFE, 0xED };

        public sealed class Entry
        {
            public uint PlatformId;
            public uint VariantId;
            public uint SubtypeId;
            public uint SocRevision;
            public uint[] Pmics = Array.Empty<uint>();
            public uint Offset;
            public uint Size;
            public byte[] Content;
        }

        public readonly bool Correct;
        public readonly uint Version;
        public readonly uint NumDtbs;
        public readonly Entry[] Entries;

        private QcdtImage(uint Version, uint NumDtbs, Entry[] Entries)
        {
            this.Version = Version;
            this.NumDtbs = NumDtbs;
            this.Entries = Entries;
            Correct = true;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static QcdtImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            for (var I = 0; I < Magic.Length; I++)
                if (Data[I] != Magic[I])
                    return null;

            var Version = ReadU32(Data, 4);
            var Count = ReadU32(Data, 8);
            if ((Version < 1) || (Version > 3) || (Count == 0) || (Count > 1024))
                return null;

            var EntrySize = Version == 1 ? 20u : Version == 2 ? 24u : 40u;
            var TableEnd = HeaderSize + (long)Count * EntrySize;
            if (TableEnd > Data.Length)
                return null;

            var Entries = new List<Entry>();
            for (var I = 0; I < Count; I++)
            {
                var Position = HeaderSize + I * (int)EntrySize;
                var Entry = new Entry
                {
                    PlatformId = ReadU32(Data, Position),
                    VariantId = ReadU32(Data, Position + 4)
                };

                if (Version > 1)
                    Entry.SubtypeId = ReadU32(Data, Position + 8);
                var SocPosition = Position + (Version > 1 ? 12 : 8);
                Entry.SocRevision = ReadU32(Data, SocPosition);
                var OffsetPosition = SocPosition + 4;
                if (Version > 2)
                {
                    var Pmics = new uint[4];
                    for (var P = 0; P < 4; P++)
                        Pmics[P] = ReadU32(Data, OffsetPosition + P * 4);
                    Entry.Pmics = Pmics;
                    OffsetPosition += 16;
                }

                Entry.Offset = ReadU32(Data, OffsetPosition);
                Entry.Size = ReadU32(Data, OffsetPosition + 4);
                if ((Entry.Size == 0) || ((ulong)Entry.Offset + Entry.Size > (ulong)Data.Length))
                    return null;
                if ((Entry.Size < 8) || !Match(Data, Entry.Offset, FdtMagic))
                    return null;

                Entry.Content = new byte[Entry.Size];
                Buffer.BlockCopy(Data, (int)Entry.Offset, Entry.Content, 0, (int)Entry.Size);
                Entries.Add(Entry);
            }

            return new QcdtImage(Version, Count, Entries.ToArray());
        }

        private static bool Match(byte[] Data, long Offset, byte[] Magic)
        {
            if ((Offset < 0) || (Offset + Magic.Length > Data.Length))
                return false;
            for (var I = 0; I < Magic.Length; I++)
                if (Data[Offset + I] != Magic[I])
                    return false;
            return true;
        }

        private static uint ReadU32(byte[] Data, long Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
