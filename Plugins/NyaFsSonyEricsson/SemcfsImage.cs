using System;
using System.Collections.Generic;

namespace NyaFsSonyEricsson
{
    /// <summary>
    /// Sony Ericsson semcfs filesystem image (the FS payload of a DB2020 `.fbn`,
    /// FS image version 26).
    ///
    /// The filesystem is a small software FTL: the usable flash is split into
    /// map blocks (one per bank/segment chunk). A map block starts with
    /// <c>DF DA 19 00 D7 98 D3 0A</c>, an id at +0x0C and is followed by a
    /// 960-entry table at +0x18. Every entry is either a 1-based logical block
    /// number (<c>0x40xxxxxx</c>) or a "not used" marker (<c>0x03FFFFFF</c>).
    /// Physical blocks are assigned to the entries in table order, so the
    /// entry index is the physical block, except after the wrap threshold
    /// described below.
    ///
    /// The maps are collected in id order. Missing ids read from offset 0 (the
    /// FS header); their entries are all unused and only advance the physical
    /// counter. For a segment of <c>S</c> blocks and <c>B</c> entries in the
    /// last map, <c>T = ceil(S / B) * B</c>; entries with index &gt;= T wrap to
    /// the beginning of the segment (<c>S + index - T</c>). This matches
    /// SEFStool v4.7 byte for byte.
    ///
    /// The resulting logical image contains several FAT12/FAT16 partitions;
    /// their boot sectors are found by scanning 512-byte sectors.
    /// </summary>
    public sealed class SemcfsImage
    {
        public const ushort HeaderMagic = 0x0003;
        public const ushort MapMagicLow = 0xDADF;
        public const ushort MapMagicHigh = 0x0019;
        public const uint MapConst = 0x0AD398D7;
        public const uint Version26 = 0x001A;
        public const int MapEntries = 960;
        public const int MapScanEntries = (0x1000 - 0x18) / 4;
        public const long MaxImageSize = 512L * 1024 * 1024;

        public sealed class Segment
        {
            public uint Start;
            public uint End;
            public ushort BlockSize;
        }

        public sealed class Partition
        {
            public int Index;
            public long BootOffset;
            public long Size;
            public string Label;
            public string Type;
        }

        public readonly byte[] Raw;
        public readonly ushort Version;
        public readonly Segment[] Segments;
        public readonly int MapCount;
        public readonly long LogicalSize;
        public readonly long MaxLogicalBlock;

        /// <summary>Normalized logical filesystem image (block size = 0x1000).</summary>
        public readonly byte[] Logical;

        public readonly Partition[] Partitions;

        private SemcfsImage(byte[] Raw, ushort Version, Segment[] Segments, int MapCount,
            long LogicalSize, long MaxLogicalBlock, byte[] Logical, Partition[] Partitions)
        {
            this.Raw = Raw;
            this.Version = Version;
            this.Segments = Segments;
            this.MapCount = MapCount;
            this.LogicalSize = LogicalSize;
            this.MaxLogicalBlock = MaxLogicalBlock;
            this.Logical = Logical;
            this.Partitions = Partitions;
        }

        public static bool Detect(byte[] Data) => TryParse(Data) != null;

        public static SemcfsImage TryParse(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 0x200) || (Data.Length > MaxImageSize))
                return null;

            if (ReadU16(Data, 0) != HeaderMagic)
                return null;

            var Version = ReadU16(Data, 2);
            if (Version != Version26)
                return null;

            var SegmentCount = ReadU32(Data, 0x08);
            if ((SegmentCount == 0) || (SegmentCount > 8))
                return null;

            var Segments = new Segment[SegmentCount];
            for (var I = 0; I < SegmentCount; I++)
            {
                var O = 0x10 + I * 0x20;
                if (O + 0x18 > Data.Length)
                    return null;

                var Seg = new Segment
                {
                    Start = ReadU32(Data, O),
                    End = ReadU32(Data, O + 0x08),
                    BlockSize = (ushort)ReadU16(Data, O + 0x14)
                };

                if ((Seg.BlockSize < 0x200) ||
                    ((Seg.BlockSize & (Seg.BlockSize - 1)) != 0))
                    return null;

                if (Seg.End < Seg.Start)
                    return null;

                Segments[I] = Seg;
            }

            // The physical image is the first segment. All BABE blocks of a DB2020
            // FS payload live in it; the second descriptor (64 MB) is unused.
            var Seg0 = Segments[0];
            var BlockSize = (int)Seg0.BlockSize;
            if (BlockSize != 0x1000)
                return null;

            var SegBlocks = ((long)Seg0.End - Seg0.Start + 1) / BlockSize;
            if ((SegBlocks <= 0) || (SegBlocks > MaxImageSize / BlockSize))
                return null;

            // Locate map blocks at fs_block boundaries. The last one wins for an id.
            var MapOffsets = new Dictionary<int, long>();
            var MaxId = -1;
            for (long B = 0; B < SegBlocks; B++)
            {
                var O = B * BlockSize;
                if (O + 0x18 > Data.Length)
                    break;

                if ((ReadU16(Data, (int)O) != MapMagicLow) ||
                    (ReadU16(Data, (int)O + 2) != MapMagicHigh) ||
                    (ReadU32(Data, (int)O + 4) != MapConst))
                    continue;

                var Id = (int)ReadU32(Data, (int)O + 0x0C);
                if ((Id < 0) || (Id > 0x40))
                    continue;

                MapOffsets[Id] = O;
                if (Id > MaxId) MaxId = Id;
            }

            if ((MaxId < 0) || (MapOffsets.Count == 0))
                return null;

            // Collect entries exactly like SEFStool: ids 0..max, missing ids read from 0.
            var Entries = new List<uint>();
            var PerMap = new Dictionary<int, int>();
            for (var Id = 0; Id <= MaxId; Id++)
            {
                var O = MapOffsets.TryGetValue(Id, out long MapOffset) ? MapOffset : 0;
                var Count = 0;
                for (var I = 0; I < MapScanEntries; I++)
                {
                    var P = O + 0x18 + I * 4;
                    if (P + 4 > Data.Length)
                        break;

                    var V = ReadU32(Data, (int)P);
                    if (((V >> 24) == 0x40) || ((V & 0xFFFFFF) == 0xFFFFFF))
                    {
                        Entries.Add(V);
                        Count++;
                    }
                }
                PerMap[Id] = Count;
            }

            if (Entries.Count == 0)
                return null;

            var LastMapCount = PerMap.TryGetValue(MaxId, out int LastCount) ? LastCount : 0;
            if (LastMapCount <= 0)
                return null;

            var A = (SegBlocks + LastMapCount - 1) / LastMapCount;
            var Threshold = A * LastMapCount;

            // The destination logical block number is 1-based in the map.
            long MaxLogical = -1;
            foreach (var V in Entries)
            {
                if ((V >> 24) != 0x40) continue;
                var L = (long)(V & 0xFFFFFF) - 1;
                if (L > MaxLogical) MaxLogical = L;
            }

            if ((MaxLogical < 0) || (MaxLogical > MaxImageSize / BlockSize - 4))
                return null;

            var LogicalBlocks = MaxLogical + 1;
            var Logical = new byte[LogicalBlocks * BlockSize];
            var RawBytes = (long)Data.Length;

            for (var I = 0; I < Entries.Count; I++)
            {
                var V = Entries[I];
                if ((V >> 24) != 0x40) continue;

                var Dest = (long)(V & 0xFFFFFF) - 1;
                var Source = (I < Threshold) ? (long)I : (SegBlocks + I - Threshold);

                if ((Source < 0) || (Source >= SegBlocks))
                    continue;
                if ((Dest < 0) || (Dest >= LogicalBlocks))
                    continue;

                var Src = Source * BlockSize;
                var Dst = Dest * BlockSize;
                if (Src + BlockSize > RawBytes)
                {
                    // The raw payload is shorter than the declared segment; the rest is erased.
                    var Available = (int)Math.Max(0, RawBytes - Src);
                    if (Available > 0)
                        Buffer.BlockCopy(Data, (int)Src, Logical, (int)Dst, Available);
                }
                else
                {
                    Buffer.BlockCopy(Data, (int)Src, Logical, (int)Dst, BlockSize);
                }
            }

            var Partitions = FindFatPartitions(Logical);
            if (Partitions.Length == 0)
                return null;

            return new SemcfsImage(Data, Version, Segments, MapOffsets.Count, LogicalBlocks * BlockSize,
                MaxLogical, Logical, Partitions);
        }

        private static Partition[] FindFatPartitions(byte[] Image)
        {
            var Result = new List<Partition>();
            long CoveredUntil = 0;

            for (long Off = 0; Off + 0x200 <= Image.Length; Off += 0x200)
            {
                if (Off < CoveredUntil)
                    continue;

                if ((Image[Off] != 0xEB) && (Image[Off] != 0xE9))
                    continue;

                if ((Image[Off + 0x1FE] != 0x55) || (Image[Off + 0x1FF] != 0xAA))
                    continue;

                var BytesPerSector = ReadU16(Image, (int)Off + 11);
                var SectorsPerCluster = Image[Off + 13];
                var Reserved = ReadU16(Image, (int)Off + 14);
                var FatCount = Image[Off + 16];
                var RootEntries = ReadU16(Image, (int)Off + 17);
                var Total16 = ReadU16(Image, (int)Off + 19);
                var Total32 = ReadU32(Image, (int)Off + 32);
                var TotalSectors = (Total16 != 0) ? Total16 : Total32;

                if ((BytesPerSector < 512) || (BytesPerSector > 4096) ||
                    ((BytesPerSector & (BytesPerSector - 1)) != 0))
                    continue;
                if ((SectorsPerCluster == 0) || ((SectorsPerCluster & (SectorsPerCluster - 1)) != 0))
                    continue;
                if ((Reserved == 0) || (FatCount == 0) || (FatCount > 4))
                    continue;
                if (TotalSectors == 0)
                    continue;

                var Size = (long)TotalSectors * BytesPerSector;
                if (Size < 0x200)
                    continue;

                if (Off + Size > Image.Length)
                    Size = Image.Length - Off;

                var Label = ReadAscii(Image, (int)Off + 43, 11);
                var Type = ReadAscii(Image, (int)Off + 54, 8);

                Result.Add(new Partition
                {
                    Index = Result.Count + 1,
                    BootOffset = Off,
                    Size = Size,
                    Label = Label,
                    Type = Type
                });

                CoveredUntil = Off + Size;
            }

            return Result.ToArray();
        }

        private static string ReadAscii(byte[] Data, int Offset, int Length)
        {
            var End = Offset;
            var Max = Math.Min(Offset + Length, Data.Length);
            while ((End < Max) && (Data[End] != 0))
                End++;

            return System.Text.Encoding.ASCII.GetString(Data, Offset, End - Offset).Trim();
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
