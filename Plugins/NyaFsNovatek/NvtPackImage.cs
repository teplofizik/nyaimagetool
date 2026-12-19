using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsNovatek
{
    /// <summary>
    /// Novatek NVTPACK firmware container (`NVTPACK_FW_HDR2`), used by Viofo
    /// (A119 V3, A329S, ...) and 70mai (A810S) dashcams:
    ///
    ///   0x00 16  GUID 07 2E 01 D6 BC 10 91 4F B2 8A 35 2F 82 26 1A 50
    ///   0x10 u32 version (0x16071515)
    ///   0x14 u32 header/partition-table offset (0x80)
    ///   0x18 u32 partition count
    ///   0x1C u32 total file size
    ///   0x20 u32 checksum method (0)
    ///   0x24 u32 checksum value (low 16 bits used, field zeroed when summing)
    ///   table at header_size: { u32 offset; u32 size; u32 id } * count
    ///   partitions aligned to 0x40 relative to the first partition offset.
    ///
    /// The whole-file checksum is the Novatek 16-bit sum:
    ///   (-(sum(words) + n*(n-1)/2)) &amp; 0xFFFF
    /// over little-endian 16-bit words of the image with the checksum field
    /// zeroed. CKSM partitions have a 0x40-byte header
    ///   "CKSM", u32 version 0x16040719, u32 0, u16 checksum @0x0C,
    ///   u32 data offset (0x40), u32 data length, u32 0, u32 9
    /// with the same checksum over the whole CKSM partition (field zeroed).
    /// </summary>
    public sealed class NvtPackImage
    {
        public static readonly byte[] Guid = new byte[]
        {
            0x07, 0x2E, 0x01, 0xD6, 0xBC, 0x10, 0x91, 0x4F,
            0xB2, 0x8A, 0x35, 0x2F, 0x82, 0x26, 0x1A, 0x50
        };

        public sealed class Partition
        {
            public int Index;
            public uint Id;
            public long Offset;
            public long Size;
            public bool IsCksm;
            public uint CksmVersion;
            public long PayloadOffset;
            public long PayloadSize;
            public ushort StoredChecksum;
            public ushort CalculatedChecksum;
            public bool ChecksumValid;
        }

        public bool Correct { get; private set; }
        public uint Version { get; private set; }
        public long HeaderSize { get; private set; }
        public long TotalSize { get; private set; }
        public uint ChecksumMethod { get; private set; }
        public uint ChecksumValue { get; private set; }
        public ushort StoredChecksum { get; private set; }
        public ushort CalculatedChecksum { get; private set; }
        public Partition[] Partitions { get; private set; }

        private NvtPackImage()
        {
            Correct = true;
            Partitions = Array.Empty<Partition>();
        }

        public static bool Detect(ImageData Image) => TryParse(Image) != null;

        public static NvtPackImage TryParse(byte[] Data) =>
            (Data == null) ? null : TryParse(new ImageData(Data));

        public static NvtPackImage TryParse(ImageData Image)
        {
            if (Image == null || Image.Length < 0x80)
                return null;

            try
            {
                var Head = Image.ReadArray(0, 0x30);
                for (int I = 0; I < Guid.Length; I++)
                    if (Head[I] != Guid[I])
                        return null;

                uint Version = Le32(Head, 0x10);
                uint HeaderSize = Le32(Head, 0x14);
                uint Count = Le32(Head, 0x18);
                uint TotalSize = Le32(Head, 0x1C);
                uint Method = Le32(Head, 0x20);
                uint ChecksumValue = Le32(Head, 0x24);

                if (HeaderSize < 0x80 || HeaderSize > 0x1000 || Count == 0 || Count > 64)
                    return null;
                if (Method != 0)
                    return null;
                if ((long)HeaderSize + (long)Count * 12 > Image.Length)
                    return null;
                if (TotalSize != Image.Length)
                    return null;

                ushort Stored = (ushort)(ChecksumValue & 0xFFFF);
                ushort Calculated = Checksum16(Image, 0, Image.Length, 0x24);
                if (Stored != Calculated)
                    return null;

                var Partitions = new List<Partition>();
                var SeenIds = new HashSet<uint>();
                long TableEnd = HeaderSize + (long)Count * 12;
                for (int I = 0; I < Count; I++)
                {
                    var Rec = Image.ReadArray(HeaderSize + I * 12, 12);
                    uint Offset = Le32(Rec, 0);
                    uint Size = Le32(Rec, 4);
                    uint Id = Le32(Rec, 8);
                    if (Size == 0 || Offset < TableEnd || (long)Offset + Size > Image.Length)
                        return null;
                    if (!SeenIds.Add(Id))
                        return null;

                    var Part = new Partition
                    {
                        Index = I,
                        Id = Id,
                        Offset = Offset,
                        Size = Size,
                        PayloadOffset = Offset,
                        PayloadSize = Size,
                        ChecksumValid = true
                    };

                    if (Size >= 0x40)
                    {
                        var Ck = Image.ReadArray(Offset, 0x40);
                        if (Ck[0] == (byte)'C' && Ck[1] == (byte)'K' && Ck[2] == (byte)'S' && Ck[3] == (byte)'M')
                        {
                            uint CkVersion = Le32(Ck, 0x04);
                            ushort CkStored = (ushort)(Le16(Ck, 0x0C));
                            uint DataOffset = Le32(Ck, 0x10);
                            uint DataLength = Le32(Ck, 0x14);
                            if (DataOffset < 0x40 || DataLength == 0 ||
                                (long)DataOffset + DataLength > Size)
                                return null;

                            ushort CkCalc = Checksum16(Image, Offset, Size, 0x0C);
                            if (CkStored != CkCalc)
                                return null;

                            Part.IsCksm = true;
                            Part.CksmVersion = CkVersion;
                            Part.StoredChecksum = CkStored;
                            Part.CalculatedChecksum = CkCalc;
                            Part.ChecksumValid = true;
                            Part.PayloadOffset = (long)Offset + DataOffset;
                            Part.PayloadSize = DataLength;
                        }
                    }

                    Partitions.Add(Part);
                }

                return new NvtPackImage
                {
                    Version = Version,
                    HeaderSize = HeaderSize,
                    TotalSize = TotalSize,
                    ChecksumMethod = Method,
                    ChecksumValue = ChecksumValue,
                    StoredChecksum = Stored,
                    CalculatedChecksum = Calculated,
                    Partitions = Partitions.ToArray()
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Novatek 16-bit firmware checksum: sum of little-endian u16 words
        /// plus the running word index (i.e. sum(words) + n*(n-1)/2), negated
        /// modulo 65536. <paramref name="ZeroOffset"/> (relative to Offset)
        /// zeroes the checksum field word while summing.
        /// </summary>
        public static ushort Checksum16(ImageData Image, long Offset, long Length, long ZeroOffset = -1)
        {
            ulong Sum = 0;
            ulong WordIndex = 0;
            long Pos = 0;
            var Buffer = new byte[65536];

            while (Pos < Length)
            {
                int Chunk = (int)Math.Min(Buffer.Length, Length - Pos);
                var Data = Image.ReadArray(Offset + Pos, Chunk);
                for (int I = 0; I < Chunk; I += 2)
                {
                    ushort W;
                    if (I + 1 < Chunk)
                        W = (ushort)(Data[I] | (Data[I + 1] << 8));
                    else
                        W = Data[I];

                    long Rel = Pos + I;
                    if (ZeroOffset >= 0 && Rel >= ZeroOffset && Rel < ZeroOffset + 2)
                        W = 0;

                    Sum += W + WordIndex;
                    WordIndex++;
                }
                Pos += Chunk;
            }

            return unchecked((ushort)(0 - (ushort)Sum));
        }

        private static ushort Le16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint Le32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
