using System;
using System.Collections.Generic;

namespace NyaFsSonyEricsson
{
    /// <summary>
    /// Sony Ericsson semcfs filesystem image (the FS payload of a `.fbn`).
    ///
    /// Three generations are understood:
    ///  - version 26 (DB2020, K800/K790): map blocks with 0x0019DADF and a
    ///    960-entry logical block table; the logical image is FAT over 0x1000
    ///    blocks; map values are 1-based;
    ///  - DB3150 (A2, K850/W910): the same map blocks, but without a separate FS
    ///    header, with 0-based map values and the map table stored after the data
    ///    blocks;
    ///  - version 23 (DB2010, K750/W800): a 0x400-block log. Each 0x400 data
    ///    block is followed by a 4-byte header, high 16 bits 0xAA00 and low 16
    ///    bits the FAT block number. The log is flattened into a block-addressed
    ///    image; the FAT volumes are then located at 0x200 boundaries because
    ///    several of them start at an odd sector (K750 root at 0x2C00, IFS at
    ///    0x2910A00). This matches SEFSTool v1.1's "FS blocks array".
    /// </summary>
    public sealed class SemcfsImage
    {
        public const ushort HeaderMagic = 0x0003;
        public const ushort MapMagicLow = 0xDADF;
        public const ushort MapMagicHigh = 0x0019;
        public const uint MapConst = 0x0AD398D7;
        public const ushort Version23 = 0x0017;
        public const ushort Version26 = 0x001A;
        public const ushort VersionDb3150 = 0x0000;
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

            /// <summary>Materialized FAT volume, or null when the partition is a slice of Logical.</summary>
            public byte[] Volume;

            /// <summary>FAT block number of the boot sector when Volume is used.</summary>
            public int LogicalBlock;

            /// <summary>The partition that should be used as the default filesystem.</summary>
            public bool Primary;
        }

        public readonly byte[] Raw;
        public readonly ushort Version;
        public readonly Segment[] Segments;
        public readonly int MapCount;
        public readonly long LogicalSize;
        public readonly long MaxLogicalBlock;

        /// <summary>Normalized logical filesystem image (block size = 0x1000, v26 only).</summary>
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
                return ParseDb3150(Data);

            switch (ReadU16(Data, 2))
            {
                case Version26:
                    return ParseV26(Data);
                case Version23:
                    return ParseV23(Data);
                default:
                    return null;
            }
        }

        private static SemcfsImage ParseDb3150(byte[] Data)
        {
            // DB3150 has no FS header: the flash image starts with the FAT volume
            // and ends with the map blocks. Every map block is 0x1000 aligned.
            var MapOffsets = new Dictionary<int, long>();
            for (long Off = 0; Off + 0x18 <= Data.Length; Off += 0x1000)
            {
                if ((ReadU16(Data, (int)Off) != MapMagicLow) ||
                    (ReadU16(Data, (int)Off + 2) != MapMagicHigh) ||
                    (ReadU32(Data, (int)Off + 4) != MapConst))
                    continue;

                var Id = (int)ReadU32(Data, (int)Off + 0x0C);
                if ((Id < 0) || (Id > 0x100))
                    continue;

                if (!MapOffsets.ContainsKey(Id))
                    MapOffsets[Id] = Off;
            }

            // A single 64 KiB window can contain a few map headers by accident;
            // a real DB3150 map table spans at least several blocks.
            if ((MapOffsets.Count < 4) || !MapOffsets.ContainsKey(0))
                return null;

            var MaxId = 0;
            foreach (var Id in MapOffsets.Keys)
                if (Id > MaxId) MaxId = Id;

            // Require a contiguous map chain; a random match would rarely produce it.
            if (MapOffsets.Count != MaxId + 1)
                return null;

            var Entries = new List<KeyValuePair<uint, long>>();
            long PhysicalBlock = 0;
            long MaxLogical = -1;

            for (var Id = 0; Id <= MaxId; Id++)
            {
                var Off = MapOffsets[Id];
                for (var I = 0; I < MapEntries; I++)
                {
                    var P = Off + 0x18 + I * 4;
                    if (P + 4 > Data.Length)
                        break;

                    var V = ReadU32(Data, (int)P);
                    if ((V >> 24) != 0x40)
                        continue;

                    var LogicalBlock = V & 0xFFFFFF;
                    if (LogicalBlock == 0xFFFFFF)   // unused (0x01FFFFFF / 0xFFFFFFFF)
                        continue;

                    Entries.Add(new KeyValuePair<uint, long>(LogicalBlock, PhysicalBlock));
                    PhysicalBlock++;

                    if (LogicalBlock > MaxLogical)
                        MaxLogical = LogicalBlock;
                }
            }

            if ((Entries.Count == 0) || (MaxLogical < 0) ||
                (MaxLogical > MaxImageSize / 0x1000 - 4))
                return null;

            var Logical = new byte[(MaxLogical + 1) * 0x1000];
            foreach (var Entry in Entries)
            {
                var Src = Entry.Value * 0x1000;
                var Dst = (long)Entry.Key * 0x1000;
                if ((Src < 0) || (Src + 0x1000 > Data.Length))
                    continue;

                Buffer.BlockCopy(Data, (int)Src, Logical, (int)Dst, 0x1000);
            }

            var Partitions = FindFatPartitions(Logical);
            if (Partitions.Length == 0)
                return null;

            Partition Primary = Partitions[0];
            foreach (var Part in Partitions)
            {
                if ((Part.Size > Primary.Size) ||
                    ((Part.Size == Primary.Size) && (Part.BootOffset < Primary.BootOffset)))
                    Primary = Part;
            }
            foreach (var Part in Partitions)
                Part.Primary = ReferenceEquals(Part, Primary);

            var Segment = new Segment
            {
                Start = 0,
                End = (uint)Data.Length,
                BlockSize = 0x1000
            };

            return new SemcfsImage(Data, VersionDb3150, new[] { Segment }, MapOffsets.Count,
                Logical.Length, MaxLogical, Logical, Partitions);
        }

        private static SemcfsImage ParseV26(byte[] Data)
        {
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

            return new SemcfsImage(Data, Version26, Segments, MapOffsets.Count, LogicalBlocks * BlockSize,
                MaxLogical, Logical, Partitions);
        }

        private static SemcfsImage ParseV23(byte[] Data)
        {
            var SegmentCount = ReadU16(Data, 0x04);
            if ((SegmentCount == 0) || (SegmentCount > 8))
                return null;

            var Start = ReadU32(Data, 0x08);
            var End = ReadU32(Data, 0x0C);
            if (End < Start)
                return null;

            const ushort BlockSize = 0x400;
            var Segments = new[]
            {
                new Segment { Start = Start, End = End, BlockSize = BlockSize }
            };

            // Version 23 log: each 0x400 data block is followed by a 4-byte header
            // (high 16 bits 0xAA00, low 16 bits the FAT block number). The scan skips
            // 4-byte alignment markers/trailers that do not form a valid record.
            var Map = new Dictionary<int, long>();
            long Position = 0;
            while (Position + 0x404 <= Data.Length)
            {
                var Header = ReadU32(Data, (int)Position + 0x400);
                if ((Header >> 16) == 0xAA00)
                {
                    var Block = (int)(Header & 0xFFFF);
                    if (!Map.ContainsKey(Block))
                        Map[Block] = Position;
                    Position += 0x404;
                }
                else
                {
                    Position += 4;
                }
            }

            if (Map.Count == 0)
                return null;

            var MaxBlock = 0;
            foreach (var Entry in Map.Keys)
            {
                if (Entry > MaxBlock)
                    MaxBlock = Entry;
            }

            var LogicalBlocks = (long)MaxBlock + 1;
            if (LogicalBlocks * BlockSize > MaxImageSize)
                return null;

            // The FAT volumes are addressed by 512-byte sectors, while the log
            // stores 0x400-byte blocks. Rebuild the flat block image first: a
            // partition may start at an odd sector and therefore half-way into a
            // block (K750 IFS/WAP/SMSDATA do), so the boot sector is not always at
            // a block boundary.
            var Logical = new byte[LogicalBlocks * BlockSize];
            foreach (var Entry in Map)
            {
                var Src = (int)Entry.Value;
                var Dst = (long)Entry.Key * BlockSize;
                var Count = (int)Math.Min(BlockSize, Data.Length - Src);
                if (Count > 0)
                    Buffer.BlockCopy(Data, Src, Logical, (int)Dst, Count);
            }

            var Partitions = FindFatPartitions(Logical);
            if (Partitions.Length == 0)
                return null;

            // The last volume may declare more sectors than were ever written to
            // the log; grow the flat image so the volume keeps its declared size
            // (the missing tail simply stays erased).
            long RequiredEnd = Logical.Length;
            foreach (var Part in Partitions)
            {
                var BytesPerSector = ReadU16(Logical, (int)Part.BootOffset + 11);
                var Total16 = ReadU16(Logical, (int)Part.BootOffset + 19);
                var Total32 = ReadU32(Logical, (int)Part.BootOffset + 32);
                var TotalSectors = (Total16 != 0) ? Total16 : Total32;
                var PartEnd = Part.BootOffset + (long)TotalSectors * BytesPerSector;
                if (PartEnd > RequiredEnd)
                    RequiredEnd = PartEnd;
            }
            if (RequiredEnd > Logical.Length)
            {
                if (RequiredEnd > MaxImageSize)
                    return null;
                Array.Resize(ref Logical, (int)RequiredEnd);
                Partitions = FindFatPartitions(Logical);
            }

            // The phone root is the largest FAT16 volume (K750: 41.6 MB). The
            // smaller FAT12 partitions stay available as secondary children.
            Partition Primary = Partitions[0];
            foreach (var Part in Partitions)
            {
                if ((Part.Size > Primary.Size) ||
                    ((Part.Size == Primary.Size) && (Part.BootOffset < Primary.BootOffset)))
                    Primary = Part;
            }
            foreach (var Part in Partitions)
                Part.Primary = ReferenceEquals(Part, Primary);

            return new SemcfsImage(Data, Version23, Segments, Map.Count, Logical.Length,
                MaxBlock, Logical, Partitions);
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
                    Type = Type,
                    Primary = (Result.Count == 0)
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
