using NyaFs.ImageFormat;
using System;
using System.IO;
using System.IO.Compression;

namespace NyaFsBflt
{
    /// <summary>
    /// uClinux bFLT (binary flat) executable. Header is 64 bytes, big-endian:
    /// magic "bFLT", version, entry, data start/end, bss end, stack size,
    /// relocation start/count, flags, build date. When flag 0x4 is set everything
    /// after the header is gzip-compressed; offsets still refer to the full
    /// uncompressed file (including the 64-byte header).
    /// </summary>
    public sealed class BfltImage
    {
        public const int HeaderSize = 64;
        private static readonly byte[] Magic = { (byte)'b', (byte)'F', (byte)'L', (byte)'T' };

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly int Version;
        public readonly uint Entry;
        public readonly uint DataStart;
        public readonly uint DataEnd;
        public readonly uint BssEnd;
        public readonly uint StackSize;
        public readonly uint RelocStart;
        public readonly uint RelocCount;
        public readonly uint Flags;
        public readonly uint BuildDate;
        public readonly byte[] Text;
        public readonly byte[] Data;
        public readonly byte[] Relocations;

        public bool Ram => (Flags & 0x1) != 0;
        public bool Got => (Flags & 0x2) != 0;
        public bool Gzip => (Flags & 0x4) != 0;
        public bool GzData => (Flags & 0x8) != 0;

        private BfltImage(ImageData Raw, int Version, uint Entry, uint DataStart, uint DataEnd,
            uint BssEnd, uint StackSize, uint RelocStart, uint RelocCount, uint Flags, uint BuildDate,
            byte[] Text, byte[] Data, byte[] Relocations)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.Entry = Entry;
            this.DataStart = DataStart;
            this.DataEnd = DataEnd;
            this.BssEnd = BssEnd;
            this.StackSize = StackSize;
            this.RelocStart = RelocStart;
            this.RelocCount = RelocCount;
            this.Flags = Flags;
            this.BuildDate = BuildDate;
            this.Text = Text;
            this.Data = Data;
            this.Relocations = Relocations;
            Correct = true;
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        public static BfltImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            byte[] Bytes;
            try { Bytes = Data.ReadArray(0, Data.Length); }
            catch { return null; }

            var Header = Slice(Bytes, 0, HeaderSize);
            for (var I = 0; I < Magic.Length; I++)
                if (Header[I] != Magic[I])
                    return null;

            var Version = (int)ReadBe32(Header, 4);
            if ((Version < 1) || (Version > 4))
                return null;

            var Entry = ReadBe32(Header, 8);
            var DataStart = ReadBe32(Header, 12);
            var DataEnd = ReadBe32(Header, 16);
            var BssEnd = ReadBe32(Header, 20);
            var StackSize = ReadBe32(Header, 24);
            var RelocStart = ReadBe32(Header, 28);
            var RelocCount = ReadBe32(Header, 32);
            var Flags = ReadBe32(Header, 36);
            var BuildDate = ReadBe32(Header, 40);

            if ((Entry < HeaderSize) || (DataStart < Entry) || (DataEnd < DataStart) ||
                (RelocStart < DataEnd) || (RelocCount > 0x100000))
                return null;

            byte[] Payload;
            if ((Flags & 0x4) != 0)
            {
                try
                {
                    var Compressed = Slice(Bytes, HeaderSize, Bytes.Length - HeaderSize);
                    using var Input = new MemoryStream(Compressed);
                    using var Gzip = new GZipStream(Input, CompressionMode.Decompress);
                    using var Output = new MemoryStream();
                    Gzip.CopyTo(Output);
                    Payload = Output.ToArray();
                }
                catch
                {
                    return null;
                }

                // Offsets include the header; compressed payload starts at 64.
                if ((Entry < HeaderSize) || (DataStart < HeaderSize) || (DataEnd < HeaderSize) || (RelocStart < HeaderSize))
                    return null;

                var EntryOffset = Entry - HeaderSize;
                var DataStartOffset = DataStart - HeaderSize;
                var DataEndOffset = DataEnd - HeaderSize;
                var RelocOffset = RelocStart - HeaderSize;
                if ((RelocOffset + (long)RelocCount * 4 > Payload.Length) ||
                    (DataEndOffset > Payload.Length) || (DataStartOffset > DataEndOffset) ||
                    (EntryOffset > DataStartOffset))
                    return null;

                return new BfltImage(Data, Version, Entry, DataStart, DataEnd, BssEnd, StackSize,
                    RelocStart, RelocCount, Flags, BuildDate,
                    Slice(Payload, (int)EntryOffset, (int)(DataStartOffset - EntryOffset)),
                    Slice(Payload, (int)DataStartOffset, (int)(DataEndOffset - DataStartOffset)),
                    Slice(Payload, (int)RelocOffset, (int)RelocCount * 4));
            }

            if ((Flags & 0x8) != 0)
            {
                // gzdata (XIP): only data/relocations are compressed; not decoded.
                return new BfltImage(Data, Version, Entry, DataStart, DataEnd, BssEnd, StackSize,
                    RelocStart, RelocCount, Flags, BuildDate,
                    null, null, null);
            }

            if ((RelocStart + (long)RelocCount * 4 > Data.Length) ||
                (DataEnd > Data.Length) || (DataStart > DataEnd) || (Entry > DataStart))
                return null;

            return new BfltImage(Data, Version, Entry, DataStart, DataEnd, BssEnd, StackSize,
                RelocStart, RelocCount, Flags, BuildDate,
                Slice(Bytes, (int)Entry, (int)(DataStart - Entry)),
                Slice(Bytes, (int)DataStart, (int)(DataEnd - DataStart)),
                Slice(Bytes, (int)RelocStart, (int)RelocCount * 4));
        }

        private static byte[] Slice(byte[] Data, int Offset, int Length)
        {
            if ((Offset < 0) || (Length < 0) || (Offset + Length > Data.Length))
                return null;

            var Result = new byte[Length];
            Buffer.BlockCopy(Data, Offset, Result, 0, Length);
            return Result;
        }

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
    }
}
