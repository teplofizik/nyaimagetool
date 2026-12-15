using NyaFs.ImageFormat;
using System;
using System.Text;

namespace NyaFsSony
{
    /// <summary>
    /// Sony TPZL partition image (`nflasha3/5/7/15/16`), used by the A6000/A6300
    /// BIONZ firmware. The container is a 16-byte header, a `(offset, size)` TOC and
    /// a sequence of independent blocks (normally 64 KiB). Every block is a series
    /// of records: either stored (`0F 00 &lt;u16 size&gt;`) or Sony LZ77 (`F0 ...`).
    ///
    /// Format reconstructed by nicolvus/a6000-fw-decomp (`tpzl.py`) and
    /// ma1co/fwtool.py (`fwtool/archive/lzpt.py`). Read-only: the image is never
    /// rebuilt here.
    /// </summary>
    public sealed class SonyTpzlImage
    {
        public const int HeaderSize = 16;
        public const int DefaultTocOffset = 0x18;

        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TPZL");
        private static readonly int[] Lengths = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 32, 64 };

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly int BlockLog2;
        public readonly long TocOffset;
        public readonly long TocSize;
        public readonly (long Offset, long Size)[] Entries = Array.Empty<(long, long)>();

        private byte[] Decompressed;
        private readonly object CacheLock = new object();

        private SonyTpzlImage(ImageData Raw, int BlockLog2, long TocOffset, long TocSize,
            (long, long)[] Entries)
        {
            this.Raw = Raw;
            this.BlockLog2 = BlockLog2;
            this.TocOffset = TocOffset;
            this.TocSize = TocSize;
            this.Entries = Entries;
            Correct = true;
        }

        public int BlockSize => 1 << BlockLog2;
        public long DecompressedSize => (long)Entries.Length * BlockSize;

        public static SonyTpzlImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < HeaderSize))
                return null;

            var Header = Data.ReadArray(0, HeaderSize);
            if (!StartsWith(Header, 0, Magic))
                return null;

            var BlockLog2 = (int)ReadLe32(Header, 4);
            var TocOffset = ReadLe32(Header, 8);
            var TocSize = ReadLe32(Header, 12);

            if ((BlockLog2 < 12) || (BlockLog2 > 20))
                return null;
            if ((TocOffset < HeaderSize) || (TocSize == 0) || (TocSize % 8 != 0) ||
                (TocOffset + TocSize > Data.Length) || (TocOffset > Int32.MaxValue))
                return null;

            var Count = (int)(TocSize / 8);
            var Entries = new (long, long)[Count];
            long Last = 0;
            for (var I = 0; I < Count; I++)
            {
                var Entry = Data.ReadArray(TocOffset + I * 8, 8);
                var Offset = ReadLe32(Entry, 0);
                var Size = ReadLe32(Entry, 4);
                if ((Offset < TocOffset + TocSize) || (Offset > Data.Length) || (Size == 0))
                    return null;
                if ((Offset < Last) || ((Offset + Size > Data.Length) && (I != Count - 1)))
                    return null;
                Entries[I] = (Offset, Size);
                Last = Offset + Size;
            }

            return new SonyTpzlImage(Data, BlockLog2, TocOffset, TocSize, Entries);
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        /// <summary>
        /// Decompresses every block. Cached, because the inspector may call the
        /// plugin more than once for the same image.
        /// </summary>
        public byte[] Decompress()
        {
            lock (CacheLock)
            {
                if (Decompressed != null)
                    return Decompressed;

                if (DecompressedSize > Int32.MaxValue)
                    return null;

                var Result = new byte[DecompressedSize];
                var PageSize = BlockSize;

                for (var I = 0; I < Entries.Length; I++)
                {
                    var (Offset, Size) = Entries[I];
                    var Available = (int)Math.Min(Size, Raw.Length - Offset);
                    var Block = Raw.ReadArray(Offset, Available);
                    var Page = DecodeBlock(Block, PageSize);
                    if (Page == null)
                        return null;

                    Buffer.BlockCopy(Page, 0, Result, I * PageSize, PageSize);
                }

                Decompressed = Result;
                return Result;
            }
        }

        /// <summary>
        /// Decodes one TPZL block into exactly <paramref name="TargetSize"/> bytes.
        /// </summary>
        public static byte[] DecodeBlock(byte[] Block, int TargetSize)
        {
            if ((Block == null) || (Block.Length == 0) || (TargetSize <= 0))
                return null;

            var Output = new byte[TargetSize];
            var OutPos = 0;
            var Pos = 0;

            while (OutPos < TargetSize)
            {
                if (Pos >= Block.Length)
                    return null;

                var Kind = Block[Pos++];
                if (Kind == 0x0F)
                {
                    // Stored record: 0F 00 <u16 size> <data>.
                    if (Pos + 3 > Block.Length)
                        return null;
                    if (Block[Pos] != 0)
                        return null;
                    var Size = Block[Pos + 1] | (Block[Pos + 2] << 8);
                    Pos += 3;
                    if ((Size <= 0) || (Pos + Size > Block.Length) || (OutPos + Size > TargetSize))
                        return null;
                    Buffer.BlockCopy(Block, Pos, Output, OutPos, Size);
                    Pos += Size;
                    OutPos += Size;
                }
                else if (Kind == 0xF0)
                {
                    if (!DecodeLzSegment(Block, ref Pos, Output, ref OutPos, TargetSize))
                        return null;
                }
                else
                {
                    return null;
                }
            }

            return (OutPos == TargetSize) ? Output : null;
        }

        private static bool DecodeLzSegment(byte[] Block, ref int Pos, byte[] Output,
            ref int OutPos, int TargetSize)
        {
            while (true)
            {
                if (Pos >= Block.Length)
                    return false;

                var Flags = Block[Pos++];

                if (Flags == 0)
                {
                    // Eight literals.
                    if (Pos + 8 > Block.Length)
                        return false;
                    for (var I = 0; I < 8; I++)
                    {
                        if (OutPos >= TargetSize)
                            return false;
                        Output[OutPos++] = Block[Pos++];
                    }
                    continue;
                }

                for (var Bit = 0; Bit < 8; Bit++)
                {
                    if ((Flags & (1 << Bit)) == 0)
                    {
                        if ((Pos >= Block.Length) || (OutPos >= TargetSize))
                            return false;
                        Output[OutPos++] = Block[Pos++];
                        continue;
                    }

                    if (Pos + 2 > Block.Length)
                        return false;
                    var B0 = Block[Pos++];
                    var B1 = Block[Pos++];
                    var Length = Lengths[B0 >> 4];
                    var Distance = ((B0 & 0x0F) << 8) | B1;

                    if (Distance == 0)
                        return true; // end of segment

                    if ((Distance > OutPos) || (OutPos + Length > TargetSize))
                        return false;

                    var Start = OutPos - Distance;
                    for (var I = 0; I < Length; I++)
                        Output[OutPos++] = Output[Start + I];
                }
            }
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
