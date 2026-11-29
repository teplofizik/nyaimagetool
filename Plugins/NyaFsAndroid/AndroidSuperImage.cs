using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace NyaFsAndroid
{
    /// <summary>
    /// Android dynamic-partition container (`super.img`), parsed from the LP
    /// metadata produced by `lpmake`. Exposes each logical partition as a child
    /// so the normal pipeline can inspect ext4/F2FS/... inside.
    ///
    /// Format reference: AOSP `system/core/fs_mgr/liblp` (`metadata_format.h`,
    /// `reader.cpp`, `utility.cpp`). Read-only: metadata and extents are never
    /// rebuilt here.
    /// </summary>
    public sealed class AndroidSuperImage
    {
        public const uint GeometryMagic = 0x616C4467;
        public const uint HeaderMagic = 0x414C5030;
        public const int SectorSize = 512;
        public const int ReservedBytes = 4096;
        public const int GeometrySize = 4096;
        public const int PrimaryGeometryOffset = ReservedBytes;
        public const int BackupGeometryOffset = ReservedBytes + GeometrySize;
        public const int MetadataStart = ReservedBytes + GeometrySize * 2;
        public const int GeometryStructSize = 52;
        public const int HeaderV10Size = 128;
        public const int HeaderV12Size = 256;
        public const int ExtentSize = 24;
        public const int PartitionSize = 52;
        public const int GroupSize = 48;
        public const int BlockDeviceEntrySize = 64;

        private const int AttrReadOnly = 1 << 0;
        private const int AttrSlotSuffixed = 1 << 1;
        private const int AttrUpdated = 1 << 2;
        private const int AttrDisabled = 1 << 3;

        private const int TargetLinear = 0;
        private const int TargetZero = 1;

        public sealed class Segment
        {
            public readonly long Offset;
            public readonly long Size;
            public readonly bool Zero;

            public Segment(long Offset, long Size, bool Zero)
            {
                this.Offset = Offset;
                this.Size = Size;
                this.Zero = Zero;
            }
        }

        public sealed class Partition
        {
            public readonly string Name;
            public readonly int Attributes;
            public readonly int GroupIndex;
            public readonly long Size;
            public readonly Segment[] Segments;
            public readonly bool Supported;
            public readonly bool Disabled;

            public Partition(string Name, int Attributes, int GroupIndex, long Size,
                Segment[] Segments, bool Supported)
            {
                this.Name = Name;
                this.Attributes = Attributes;
                this.GroupIndex = GroupIndex;
                this.Size = Size;
                this.Segments = Segments;
                this.Supported = Supported;
                Disabled = (Attributes & AttrDisabled) != 0;
            }
        }

        public readonly bool Correct;
        public readonly ImageData Raw;
        public readonly int MajorVersion;
        public readonly int MinorVersion;
        public readonly int HeaderSize;
        public readonly int MetadataMaxSize;
        public readonly int MetadataSlotCount;
        public readonly int LogicalBlockSize;
        public readonly Partition[] Partitions;
        public readonly string[] Groups;
        public readonly string BlockDeviceName;
        public readonly long BlockDeviceSize;
        public readonly long FirstLogicalSector;

        private AndroidSuperImage(ImageData Raw, int Major, int Minor, int HeaderSize,
            int MetadataMaxSize, int MetadataSlotCount, int LogicalBlockSize,
            Partition[] Partitions, string[] Groups, string BlockDeviceName,
            long BlockDeviceSize, long FirstLogicalSector)
        {
            this.Raw = Raw;
            this.MajorVersion = Major;
            this.MinorVersion = Minor;
            this.HeaderSize = HeaderSize;
            this.MetadataMaxSize = MetadataMaxSize;
            this.MetadataSlotCount = MetadataSlotCount;
            this.LogicalBlockSize = LogicalBlockSize;
            this.Partitions = Partitions;
            this.Groups = Groups;
            this.BlockDeviceName = BlockDeviceName;
            this.BlockDeviceSize = BlockDeviceSize;
            this.FirstLogicalSector = FirstLogicalSector;
            Correct = true;
        }

        public static AndroidSuperImage TryParse(ImageData Data)
        {
            if ((Data == null) || (Data.Length < MetadataStart))
                return null;

            if (!TryReadGeometry(Data, PrimaryGeometryOffset, out var Geometry) &&
                !TryReadGeometry(Data, BackupGeometryOffset, out Geometry))
                return null;

            var MetadataMaxSize = (int)Geometry.MetadataMaxSize;
            var SlotCount = (int)Geometry.SlotCount;
            if ((MetadataMaxSize <= 0) || (SlotCount <= 0) || (SlotCount > 4))
                return null;

            var TotalMetadata = MetadataStart + (long)MetadataMaxSize * SlotCount * 2;
            if (TotalMetadata > Data.Length)
                return null;

            var SlotOffset = MetadataStart;
            var BackupOffset = MetadataStart + (long)MetadataMaxSize * SlotCount;

            var Header = ReadHeader(Data, SlotOffset, MetadataMaxSize) ??
                         ReadHeader(Data, BackupOffset, MetadataMaxSize);
            if (Header == null)
                return null;
            if (Header.BlockDevices.Length == 0)
                return null;

            var Partitions = new Partition[Header.Partitions.Length];
            var Groups = new string[Header.Groups.Length];
            for (var I = 0; I < Groups.Length; I++)
                Groups[I] = Header.Groups[I].Name;

            for (var I = 0; I < Partitions.Length; I++)
            {
                var P = Header.Partitions[I];
                var Name = P.Name;
                if ((P.Attributes & AttrSlotSuffixed) != 0)
                    Name += "_a"; // slot 0

                var Segments = new List<Segment>();
                long Total = 0;
                var Supported = true;
                for (var E = 0; E < P.NumExtents; E++)
                {
                    var Extent = Header.Extents[P.FirstExtent + E];
                    var Size = (long)Extent.NumSectors * SectorSize;
                    Total += Size;

                    if (Extent.TargetType == TargetZero)
                    {
                        Segments.Add(new Segment(-1, Size, true));
                    }
                    else if (Extent.TargetType == TargetLinear)
                    {
                        if (Extent.TargetSource != 0)
                        {
                            Supported = false;
                            continue;
                        }
                        var Offset = (long)Extent.TargetData * SectorSize;
                        if ((Offset < 0) || (Offset + Size > Data.Length))
                            Supported = false;
                        Segments.Add(new Segment(Offset, Size, false));
                    }
                    else
                    {
                        Supported = false;
                    }
                }

                Partitions[I] = new Partition(Name, P.Attributes, P.GroupIndex, Total,
                    Segments.ToArray(), Supported);
            }

            var Device = Header.BlockDevices.Length > 0 ? Header.BlockDevices[0] : default;

            return new AndroidSuperImage(Data, Header.Major, Header.Minor, Header.HeaderSize,
                MetadataMaxSize, SlotCount, (int)Geometry.LogicalBlockSize, Partitions,
                Groups, Device.Name, (long)Device.Size, (long)Device.FirstLogicalSector);
        }

        public static bool Detect(ImageData Data) => TryParse(Data) != null;

        /// <summary>
        /// Loads the partition content when it is a single contiguous extent.
        /// Large partitions are exposed as a lazy window; small ones are copied so
        /// filesystem readers that still require a byte[] can see them.
        /// </summary>
        public byte[] GetContent(Partition Partition, out ImageData Window)
        {
            Window = null;
            if (!Partition.Supported || (Partition.Segments.Length == 0))
                return null;

            const long MaterializeLimit = 64L * 1024 * 1024;

            if (Partition.Segments.Length == 1)
            {
                var Segment = Partition.Segments[0];
                if (Segment.Zero)
                    return new byte[Segment.Size];

                if (Segment.Size > MaterializeLimit)
                {
                    Window = Raw.Window(Segment.Offset, Segment.Size, Partition.Name);
                    return null;
                }

                return Raw.ReadArray(Segment.Offset, Segment.Size);
            }

            if (Partition.Size > Int32.MaxValue)
                return null;

            var Result = new byte[Partition.Size];
            long Position = 0;
            foreach (var Segment in Partition.Segments)
            {
                if (Segment.Zero)
                {
                    Position += Segment.Size;
                    continue;
                }
                var Chunk = Raw.ReadArray(Segment.Offset, Segment.Size);
                Buffer.BlockCopy(Chunk, 0, Result, (int)Position, Chunk.Length);
                Position += Segment.Size;
            }
            return Result;
        }

        private sealed class GeometryInfo
        {
            public uint MetadataMaxSize;
            public uint SlotCount;
            public uint LogicalBlockSize;
        }

        private static bool TryReadGeometry(ImageData Data, long Offset, out GeometryInfo Geometry)
        {
            Geometry = null;
            if (Offset + GeometryStructSize > Data.Length)
                return false;

            var Raw = Data.ReadArray(Offset, GeometryStructSize);
            if (ReadLe32(Raw, 0) != GeometryMagic)
                return false;

            var StructSize = ReadLe32(Raw, 4);
            if (StructSize != GeometryStructSize)
                return false;

            var MetadataMaxSize = ReadLe32(Raw, 40);
            var SlotCount = ReadLe32(Raw, 44);
            var LogicalBlockSize = ReadLe32(Raw, 48);

            if ((MetadataMaxSize == 0) || (MetadataMaxSize % SectorSize != 0) ||
                (SlotCount == 0) || (SlotCount > 4) ||
                (LogicalBlockSize < SectorSize) || (LogicalBlockSize % SectorSize != 0))
                return false;

            var Copy = (byte[])Raw.Clone();
            Array.Clear(Copy, 8, 32);
            var Hash = SHA256.HashData(Copy);
            for (var I = 0; I < 32; I++)
                if (Hash[I] != Raw[8 + I])
                    return false;

            Geometry = new GeometryInfo
            {
                MetadataMaxSize = MetadataMaxSize,
                SlotCount = SlotCount,
                LogicalBlockSize = LogicalBlockSize
            };
            return true;
        }

        private sealed class TableDescriptor
        {
            public uint Offset;
            public uint Entries;
            public uint EntrySize;
        }

        private sealed class PartitionEntry
        {
            public string Name;
            public int Attributes;
            public int FirstExtent;
            public int NumExtents;
            public int GroupIndex;
        }

        private sealed class ExtentEntry
        {
            public ulong NumSectors;
            public int TargetType;
            public ulong TargetData;
            public int TargetSource;
        }

        private sealed class GroupEntry
        {
            public string Name;
        }

        private sealed class BlockDeviceEntry
        {
            public string Name;
            public ulong FirstLogicalSector;
            public ulong Size;
        }

        private sealed class Metadata
        {
            public int Major;
            public int Minor;
            public int HeaderSize;
            public PartitionEntry[] Partitions;
            public ExtentEntry[] Extents;
            public GroupEntry[] Groups;
            public BlockDeviceEntry[] BlockDevices;
        }

        private static Metadata ReadHeader(ImageData Data, long Offset, int MetadataMaxSize)
        {
            if (Offset + HeaderV10Size > Data.Length)
                return null;

            var Base = Data.ReadArray(Offset, HeaderV10Size);
            if (ReadLe32(Base, 0) != HeaderMagic)
                return null;

            var Major = ReadLe16(Base, 4);
            var Minor = ReadLe16(Base, 6);
            var HeaderSize = (int)ReadLe32(Base, 8);
            var TablesSize = (int)ReadLe32(Base, 44);

            if ((Major != 10) || (Minor > 2) ||
                ((HeaderSize != HeaderV10Size) && (HeaderSize != HeaderV12Size)) ||
                (HeaderSize > MetadataMaxSize) || (TablesSize < 0) ||
                (TablesSize > MetadataMaxSize) || (HeaderSize + TablesSize > MetadataMaxSize) ||
                (Offset + HeaderSize + TablesSize > Data.Length))
                return null;

            var RawHeader = Data.ReadArray(Offset, HeaderSize);
            var HeaderCopy = (byte[])RawHeader.Clone();
            Array.Clear(HeaderCopy, 12, 32);
            var HeaderHash = SHA256.HashData(HeaderCopy);
            for (var I = 0; I < 32; I++)
                if (HeaderHash[I] != RawHeader[12 + I])
                    return null;

            var Tables = Data.ReadArray(Offset + HeaderSize, TablesSize);
            var TablesHash = SHA256.HashData(Tables);
            for (var I = 0; I < 32; I++)
                if (TablesHash[I] != RawHeader[48 + I])
                    return null;

            var PartitionsDesc = ReadDescriptor(RawHeader, 80);
            var ExtentsDesc = ReadDescriptor(RawHeader, 92);
            var GroupsDesc = ReadDescriptor(RawHeader, 104);
            var DevicesDesc = ReadDescriptor(RawHeader, 116);

            if (!ValidateTable(PartitionsDesc, PartitionSize, TablesSize) ||
                !ValidateTable(ExtentsDesc, ExtentSize, TablesSize) ||
                !ValidateTable(GroupsDesc, GroupSize, TablesSize) ||
                !ValidateTable(DevicesDesc, BlockDeviceEntrySize, TablesSize))
                return null;

            var Partitions = new PartitionEntry[PartitionsDesc.Entries];
            for (var I = 0; I < Partitions.Length; I++)
            {
                var Entry = Slice(Tables, PartitionsDesc, I, PartitionSize);
                Partitions[I] = new PartitionEntry
                {
                    Name = CStr(Entry, 0, 36),
                    Attributes = (int)ReadLe32(Entry, 36),
                    FirstExtent = (int)ReadLe32(Entry, 40),
                    NumExtents = (int)ReadLe32(Entry, 44),
                    GroupIndex = (int)ReadLe32(Entry, 48)
                };

                if ((Partitions[I].FirstExtent + Partitions[I].NumExtents > ExtentsDesc.Entries) ||
                    (Partitions[I].GroupIndex >= GroupsDesc.Entries))
                    return null;
            }

            var Extents = new ExtentEntry[ExtentsDesc.Entries];
            for (var I = 0; I < Extents.Length; I++)
            {
                var Entry = Slice(Tables, ExtentsDesc, I, ExtentSize);
                Extents[I] = new ExtentEntry
                {
                    NumSectors = ReadLe64(Entry, 0),
                    TargetType = (int)ReadLe32(Entry, 8),
                    TargetData = ReadLe64(Entry, 12),
                    TargetSource = (int)ReadLe32(Entry, 20)
                };
            }

            var Groups = new GroupEntry[GroupsDesc.Entries];
            for (var I = 0; I < Groups.Length; I++)
            {
                var Entry = Slice(Tables, GroupsDesc, I, GroupSize);
                Groups[I] = new GroupEntry { Name = CStr(Entry, 0, 36) };
            }

            var Devices = new BlockDeviceEntry[DevicesDesc.Entries];
            for (var I = 0; I < Devices.Length; I++)
            {
                var Entry = Slice(Tables, DevicesDesc, I, BlockDeviceEntrySize);
                Devices[I] = new BlockDeviceEntry
                {
                    FirstLogicalSector = ReadLe64(Entry, 0),
                    Size = ReadLe64(Entry, 16),
                    Name = CStr(Entry, 24, 36)
                };
            }

            return new Metadata
            {
                Major = Major,
                Minor = Minor,
                HeaderSize = HeaderSize,
                Partitions = Partitions,
                Extents = Extents,
                Groups = Groups,
                BlockDevices = Devices
            };
        }

        private static TableDescriptor ReadDescriptor(byte[] Header, int Offset) => new TableDescriptor
        {
            Offset = ReadLe32(Header, Offset),
            Entries = ReadLe32(Header, Offset + 4),
            EntrySize = ReadLe32(Header, Offset + 8)
        };

        private static bool ValidateTable(TableDescriptor Table, int MinimumEntrySize, int TablesSize)
        {
            if ((Table.EntrySize < MinimumEntrySize) || (Table.Offset > TablesSize))
                return false;
            var TableSize = (ulong)Table.Entries * Table.EntrySize;
            return TableSize <= (ulong)(TablesSize - Table.Offset);
        }

        private static byte[] Slice(byte[] Tables, TableDescriptor Table, int Index, int Size)
        {
            var Offset = (int)Table.Offset + Index * (int)Table.EntrySize;
            var Result = new byte[Size];
            Buffer.BlockCopy(Tables, Offset, Result, 0, Size);
            return Result;
        }

        private static string CStr(byte[] Data, int Offset, int Size)
        {
            var End = Offset;
            var Limit = Math.Min(Offset + Size, Data.Length);
            while ((End < Limit) && (Data[End] != 0))
                End++;
            return Encoding.ASCII.GetString(Data, Offset, End - Offset);
        }

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong ReadLe64(byte[] Data, int Offset) =>
            ReadLe32(Data, Offset) | ((ulong)ReadLe32(Data, Offset + 4) << 32);
    }
}
