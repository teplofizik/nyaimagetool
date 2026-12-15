using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.IO;

namespace NyaFsAncientFs
{
    /// <summary>
    /// A sector source for the TRSDOS family: a volume of cylinders, sides and
    /// sectors, such as a DMK floppy or an HDV partition.
    /// </summary>
    public interface ITrsdosSectorSource
    {
        int CylinderCount { get; }
        int PhysicalSides { get; }
        int SectorsPerTrack { get; }
        int SectorBase { get; }
        byte[] ReadSector(int Cylinder, int Side, int Sector);
    }

    /// <summary>
    /// Reader for the TRS-80 TRSDOS family on DMK images:
    /// TRSDOS 2.3/6, LDOS 5 and LS-DOS 6 (0-based sectors, 5- or 6-sector
    /// granules, 32-byte entries); TRSDOS 1.3 (1-based sectors, 3-sector
    /// granules, 48-byte entries, 13 extents); and TRSDOS 2.7DD/2.8
    /// (1-based sectors, 3-sector granules, 32-byte entries with five
    /// extents and a system-file table at HIT 0xD0).
    /// </summary>
    public sealed class TrsDosReader : IFilesystemReader
    {
        private const int HeaderSize = 16;
        private const int TrackHeaderSize = 128;
        private const int SectorSize = 256;
        private const int GatCylinderCountOffset = 0xCC;
        private const int HitSector = 1;

        private enum Variant
        {
            LsDos,
            TrsDos13,
            TrsDos27
        }

        private sealed class FileEntry
        {
            public string Name;
            public string Path;
            public uint Size;
            public uint Mode;
            public byte[] Raw;
            public List<Extent> Extents;
        }

        private readonly struct Extent
        {
            public readonly int Cylinder;
            public readonly int GranuleOffset;
            public readonly int GranuleCount;

            public Extent(int Cylinder, int GranuleOffset, int GranuleCount)
            {
                this.Cylinder = Cylinder;
                this.GranuleOffset = GranuleOffset;
                this.GranuleCount = GranuleCount;
            }
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public FilesystemItemType Type;
            public uint Size;
            public uint Mode;
            public FileEntry File;
            public readonly List<Node> Children = new List<Node>();
        }

        private sealed class Layout
        {
            public Variant Variant;
            public int EntrySize;
            public int GranulesPerTrack;
            public int GranulesPerLump;
            public int SectorsPerGranule;
            public int AllocationSides;
            public int ExtentsPerEntry;
            public int CountBasis;
            public bool HasChain;
            public bool LinearHit;
            public int SystemTableOffset;
            public int SystemFileCount;
            public bool SystemUsesSectorCounts;
        }

        private sealed class ParsedImage
        {
            public ITrsdosSectorSource Source;
            public int SectorsPerTrack;
            public int CylinderCount;
            public int PhysicalSides;
            public int AllocationSides;
            public int DirectoryTrack;
            public int DirectoryEntrySectors;
            public Layout Layout;
            public Dictionary<int, byte[]> Entries;
        }

        private sealed class DmkSectorSource : ITrsdosSectorSource
        {
            private readonly Dictionary<int, byte[]>[] Tracks;

            public int CylinderCount { get; }
            public int PhysicalSides { get; }
            public int SectorsPerTrack { get; }
            public int SectorBase { get; }

            public DmkSectorSource(Dictionary<int, byte[]>[] Tracks, int CylinderCount,
                int PhysicalSides, int SectorsPerTrack, int SectorBase)
            {
                this.Tracks = Tracks;
                this.CylinderCount = CylinderCount;
                this.PhysicalSides = PhysicalSides;
                this.SectorsPerTrack = SectorsPerTrack;
                this.SectorBase = SectorBase;
            }

            public byte[] ReadSector(int Cylinder, int Side, int Sector)
            {
                int Track = Cylinder * PhysicalSides + Side;
                if ((Track < 0) || (Track >= Tracks.Length))
                    return null;
                return Tracks[Track].TryGetValue(Sector + SectorBase, out var Data) ? Data : null;
            }
        }

        /// <summary>
        /// A hard disk partition laid out as one long logical side: logical cylinder
        /// <c>c</c> holds <c>sectorsPerCylinder</c> consecutive sectors.
        /// </summary>
        private sealed class LinearSectorSource : ITrsdosSectorSource
        {
            private readonly byte[] Data;
            private readonly int SectorsPerCylinder;

            public int CylinderCount { get; }
            public int PhysicalSides => 1;
            public int SectorsPerTrack => SectorsPerCylinder;
            public int SectorBase => 0;

            public LinearSectorSource(byte[] Data, int SectorsPerCylinder)
            {
                this.Data = Data;
                this.SectorsPerCylinder = SectorsPerCylinder;
                CylinderCount = SectorsPerCylinder > 0
                    ? Data.Length / (SectorsPerCylinder * SectorSize)
                    : 0;
            }

            public byte[] ReadSector(int Cylinder, int Side, int Sector)
            {
                if ((Side != 0) || (Cylinder < 0) || (Cylinder >= CylinderCount) ||
                    (Sector < 0) || (Sector >= SectorsPerCylinder))
                    return null;

                long Offset = ((long)Cylinder * SectorsPerCylinder + Sector) * SectorSize;
                if (Offset + SectorSize > Data.Length)
                    return null;

                var Result = new byte[SectorSize];
                Array.Copy(Data, Offset, Result, 0, SectorSize);
                return Result;
            }
        }

        private readonly ITrsdosSectorSource Source;
        private readonly int GranulesPerTrack;
        private readonly int GranulesPerLump;
        private readonly int SectorsPerGranule;
        private readonly int PhysicalSides;
        private readonly int AllocationSides;
        private readonly int CylinderCount;
        private readonly int DirectoryEntrySectors;
        private readonly Layout L;
        private readonly int DirectoryTrack;
        private readonly Dictionary<int, byte[]> EntriesByLocator =
            new Dictionary<int, byte[]>();
        private readonly Dictionary<string, FileEntry> Files =
            new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        private readonly Node Root;

        public long VolumeBytes { get; }

        public TrsDosReader(byte[] Data)
        {
            if (!TryReadDmk(Data, out var Image) && !TryReadHardDisk(Data, out Image))
                throw new InvalidOperationException(
                    "Not a supported TRS-80 TRSDOS/LS-DOS image");

            Source = Image.Source;
            L = Image.Layout;
            GranulesPerTrack = L.GranulesPerTrack;
            GranulesPerLump = L.GranulesPerLump;
            SectorsPerGranule = L.SectorsPerGranule;
            PhysicalSides = Image.PhysicalSides;
            AllocationSides = Image.AllocationSides;
            CylinderCount = Image.CylinderCount;
            DirectoryTrack = Image.DirectoryTrack;
            DirectoryEntrySectors = Image.DirectoryEntrySectors;
            EntriesByLocator = Image.Entries;
            VolumeBytes = (long)CylinderCount * PhysicalSides * Image.SectorsPerTrack * SectorSize;

            Root = new Node
            {
                Name = "",
                Path = "",
                Type = FilesystemItemType.Directory,
                Mode = 0x1ED
            };

            foreach (var Pair in EntriesByLocator)
            {
                if (!IsPrimaryEntry(Pair.Value, L.EntrySize))
                    continue;

                var File = BuildFile(Pair.Value, Pair.Key);
                if (File == null)
                    continue;

                Files[File.Path] = File;
                Root.Children.Add(new Node
                {
                    Name = File.Name,
                    Path = File.Path,
                    Type = FilesystemItemType.File,
                    Size = File.Size,
                    Mode = File.Mode,
                    File = File
                });
            }

            if (L.Variant != Variant.LsDos)
                AddSystemFiles();
        }

        public static bool TryDetect(byte[] Data, string SourceName)
        {
            if (!HasDmkExtension(SourceName))
                return TryReadHardDisk(Data, out _);
            if (!TryReadDmk(Data, out var Image))
                return false;

            if (Image.Layout.Variant == Variant.LsDos)
            {
                foreach (var Pair in Image.Entries)
                {
                    if (!IsPrimaryEntry(Pair.Value, Image.Layout.EntrySize))
                        continue;
                    string Name = DecodeField(Pair.Value, 5, 8);
                    string Extension = DecodeField(Pair.Value, 13, 3);
                    string FullName = Extension.Length == 0 ? Name : Name + "." + Extension;
                    if (String.Equals(FullName, "BOOT.SYS", StringComparison.Ordinal) ||
                        String.Equals(FullName, "DIR.SYS", StringComparison.Ordinal))
                        return true;
                }

                // MultiDOS data disks have no BOOT.SYS/DIR.SYS entry; accept
                // them when the HIT agrees with every primary entry.
                var MultiHit = Image.Source.ReadSector(Image.DirectoryTrack, 0, HitSector);
                if (MultiHit == null)
                    return false;

                int MultiPrimaries = 0;
                int MultiMatches = 0;
                foreach (var Pair in Image.Entries)
                {
                    if (!IsPrimaryEntry(Pair.Value, Image.Layout.EntrySize))
                        continue;
                    MultiPrimaries++;
                    if (MultiHit[Pair.Key] == HashEntryName(Pair.Value))
                        MultiMatches++;
                }
                return (MultiPrimaries > 0) && (MultiMatches == MultiPrimaries);
            }

            // TRSDOS 1.3 and 2.7 keep their system files in the HIT table, so
            // there may be no directory entries at all. A disk with entries
            // must agree with at least one HIT hash (or have an unused HIT,
            // as some copiers write it).
            int Primaries = 0;
            int Matches = 0;
            var Hit = Image.Source.ReadSector(Image.DirectoryTrack, 0, HitSector);
            if (Hit == null)
                return false;
            foreach (var Pair in Image.Entries)
            {
                if (!IsPrimaryEntry(Pair.Value, Image.Layout.EntrySize))
                    continue;
                Primaries++;
                if (Hit[Pair.Key] == HashEntryName(Pair.Value))
                    Matches++;
            }

            if (Primaries > 0 && Matches == 0)
            {
                for (int I = 0; I < (Image.Layout.LinearHit ? 128 : 0xE0); I++)
                    if (Hit[I] != 0)
                        return false;
            }
            return true;
        }

        public byte[] Read(string Path)
        {
            var Key = Normalize(Path);
            return Files.TryGetValue(Key, out var File) ? ReadFile(File) : null;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();

            var Parent = Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                Result.Add(new FilesystemEntry(
                    Child.Type,
                    Combine(Parent, Child.Name),
                    0,
                    0,
                    Child.Mode,
                    Child.Size));
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0x1ED;
            return true;
        }

        private FileEntry BuildFile(byte[] Entry, int Locator)
        {
            var Name = DecodeField(Entry, 5, 8);
            var Extension = DecodeField(Entry, 13, 3);
            if (Name.Length == 0)
                return null;

            var FullName = Extension.Length == 0 ? Name : Name + "." + Extension;
            int Level = Entry[0] & 0x07;
            uint Mode = Level >= 5 ? 0x124u : 0x1A4u;

            var Extents = ReadExtents(Entry, Locator);
            uint Size = ReadSize(Entry);

            // Some formatters write a sector count that runs one sector past the
            // file's own granules (the 1-head hard disk BOOT.SYS does); the
            // reference tools clip to the allocated space, so do the same.
            long Allocated = 0;
            foreach (var Extent in Extents)
                Allocated += (long)Extent.GranuleCount * SectorsPerGranule * SectorSize;
            if ((Extents.Count > 0) && (Size > Allocated))
                Size = (uint)Allocated;

            return new FileEntry
            {
                Name = Sanitize(FullName),
                Path = Sanitize(FullName),
                Size = Size,
                Mode = Mode,
                Raw = Entry,
                Extents = Extents
            };
        }

        private byte[] ReadFile(FileEntry File)
        {
            var Result = new byte[File.Size];
            int Written = 0;

            foreach (var Extent in File.Extents)
            {
                int Linear = Extent.Cylinder * GranulesPerLump + Extent.GranuleOffset;
                for (int Granule = 0; (Granule < Extent.GranuleCount) && (Written < Result.Length);
                     Granule++)
                {
                    int Index = Linear + Granule;
                    int Cylinder = Index / GranulesPerLump;
                    int LumpGranule = Index % GranulesPerLump;
                    int Side = LumpGranule / GranulesPerTrack;
                    int GranuleInTrack = LumpGranule % GranulesPerTrack;
                    if (Cylinder >= CylinderCount)
                        break;

                    int FirstSector = GranuleInTrack * SectorsPerGranule;
                    for (int SectorOffset = 0;
                         (SectorOffset < SectorsPerGranule) && (Written < Result.Length);
                         SectorOffset++)
                    {
                        var Data = ReadSector(Cylinder, Side, FirstSector + SectorOffset);
                        if (Data == null)
                            continue;

                        int Copy = Math.Min(Data.Length, Result.Length - Written);
                        Array.Copy(Data, 0, Result, Written, Copy);
                        Written += Copy;
                    }
                }
            }
            return Result;
        }

        private List<Extent> ReadExtents(byte[] Entry, int Locator)
        {
            var Result = new List<Extent>();
            if (!L.HasChain)
            {
                for (int Index = 0; Index < L.ExtentsPerEntry; Index++)
                {
                    int Offset = 22 + Index * 2;
                    int Cylinder = Entry[Offset];
                    int Info = Entry[Offset + 1];
                    if (Cylinder == 0xFF)
                        break;

                    int Count = (Info & 0x1F) + L.CountBasis;
                    if (Count <= 0)
                        continue;
                    Result.Add(new Extent(Cylinder, (Info >> 5) & 0x07, Count));
                }
                return Result;
            }

            var Visited = new HashSet<int>();
            var Current = Entry;
            int CurrentLocator = Locator;
            while ((Current != null) && Visited.Add(CurrentLocator))
            {
                for (int Index = 0; Index < L.ExtentsPerEntry; Index++)
                {
                    int Offset = 22 + Index * 2;
                    int Cylinder = Current[Offset];
                    int Info = Current[Offset + 1];
                    if ((Cylinder == 0xFF) || (Cylinder == 0xFE))
                        break;

                    Result.Add(new Extent(Cylinder, (Info >> 5) & 0x07,
                        (Info & 0x1F) + L.CountBasis));
                }

                if (Current[30] != 0xFE)
                    break;

                int Next = Current[31];
                if ((Next == 0xFF) || !EntriesByLocator.TryGetValue(Next, out Current))
                    break;
                CurrentLocator = Next;
            }
            return Result;
        }

        private uint ReadSize(byte[] Entry)
        {
            int SectorCount = Entry[20] | (Entry[21] << 8);
            int EofOffset = Entry[3];
            int Size = SectorCount * SectorSize + EofOffset;

            // Only the 2.3 family counts a partly filled last sector in the
            // sector count; byte 3 holds the bytes used in that sector.
            if ((L.Variant == Variant.LsDos) && (EofOffset > 0))
                Size -= SectorSize;
            return (uint)(Size > 0 ? Size : 0);
        }

        private static bool IsPrimaryEntry(byte[] Entry, int EntrySize)
        {
            int Attr = Entry[0];
            if ((Attr & 0x10) == 0)
                return false;
            if ((Attr & 0x80) != 0)
                return false;
            if (Entry.Length < EntrySize)
                return false;

            for (int I = 5; I < 16; I++)
            {
                if ((Entry[I] < 32) || (Entry[I] > 126))
                    return false;
            }

            char First = (char)Entry[5];
            return (First != ' ') && (First != '\0');
        }

        private byte[] ReadSector(int Cylinder, int Side, int Sector) =>
            Source.ReadSector(Cylinder, Side, Sector);

        private static bool TryReadDmk(byte[] Data, out ParsedImage Image)
        {
            Image = null;

            if (!TryReadTracks(Data, out var Tracks, out int TrackCount, out int CylinderCount,
                    out int PhysicalSides, out int SectorBase, out int SectorsPerTrack))
                return false;

            byte[] Boot = Tracks[0].TryGetValue(SectorBase, out var BootSector)
                ? BootSector : null;
            int Named = -1;
            if (Boot != null)
            {
                Named = SectorBase == 0 ? Boot[2] : Boot[1];
                if ((Named < 0) || (Named > 100))
                    Named = -1;
            }

            var Candidates = new List<int>();
            if (Named >= 0)
                Candidates.Add(Named);
            if ((SectorsPerTrack == 18) && !Candidates.Contains(20))
                Candidates.Add(20);
            if (!Candidates.Contains(17))
                Candidates.Add(17);

            var SectorSource = new DmkSectorSource(Tracks, CylinderCount, PhysicalSides,
                SectorsPerTrack, SectorBase);
            int EntrySectors = Math.Min(SectorsPerTrack - 2, 32);

            foreach (int DirectoryTrack in Candidates)
            {
                if (DirectoryTrack >= CylinderCount)
                    continue;
                int DirectoryTrackIndex = DirectoryTrack * PhysicalSides;
                if (!Tracks[DirectoryTrackIndex].TryGetValue(SectorBase, out var Gat) ||
                    !Tracks[DirectoryTrackIndex].TryGetValue(SectorBase + HitSector, out var Hit))
                    continue;

                int AllocationSides = 1;
                if (SectorBase == 0)
                {
                    AllocationSides = (Gat[0xCD] & 0x20) != 0 ? 2 : 1;
                    if (AllocationSides > PhysicalSides)
                        AllocationSides = 1;
                }

                var Layouts = CandidateLayouts(SectorBase, SectorsPerTrack, Gat,
                    AllocationSides, CylinderCount);
                Layout Best = null;
                Dictionary<int, byte[]> BestEntries = null;
                int BestScore = -1;

                foreach (var Layout in Layouts)
                {
                    if (!CheckLayout(Layout, Boot, Gat, DirectoryTrack, CylinderCount))
                        continue;

                    var Entries = ReadDirectoryEntries(SectorSource, DirectoryTrack,
                        EntrySectors, Layout, out int Primaries);
                    int Matches = CountHashMatches(Entries, Layout, Hit);
                    int Score = Matches * 10 + Primaries;
                    // Prefer the side count that the disk's own flags name,
                    // and the directory cylinder named by the boot sector.
                    if ((SectorBase == 0) &&
                        (((Gat[0xCD] & 0x20) != 0) == (AllocationSides == 2)))
                        Score++;
                    if (DirectoryTrack == Named)
                        Score++;
                    if (Score > BestScore)
                    {
                        Best = Layout;
                        BestEntries = Entries;
                        BestScore = Score;
                    }
                }

                if (Best == null)
                    continue;

                Image = new ParsedImage
                {
                    Source = SectorSource,
                    SectorsPerTrack = SectorsPerTrack,
                    CylinderCount = CylinderCount,
                    PhysicalSides = PhysicalSides,
                    AllocationSides = AllocationSides,
                    DirectoryTrack = DirectoryTrack,
                    DirectoryEntrySectors = EntrySectors,
                    Layout = Best,
                    Entries = BestEntries
                };
                return true;
            }

            return false;
        }

        /// <summary>
        /// Parse a hard disk partition that is presented as one long logical side
        /// (<c>heads * 32</c> sectors per logical cylinder), as an HDV partition is.
        /// The layout comes from the GAT's media data block (RSH driver) or, without
        /// it, from the LDOS/LS-DOS/DOSPLUS version bytes.
        /// </summary>
        private static bool TryReadHardDisk(byte[] Data, out ParsedImage Image)
        {
            Image = null;
            if ((Data == null) || (Data.Length < 2 * SectorSize) ||
                ((Data.Length % SectorSize) != 0))
                return false;

            var Boot = ReadLinearSector(Data, 0, 0, 32);
            if ((Boot == null) || (Boot[1] != 0xFE))
                return false;

            int DirectoryTrack = Boot[2] & 0x7F;

            for (int Heads = 1; Heads <= 8; Heads++)
            {
                int SectorsPerCylinder = Heads * 32;
                long CylinderBytes = (long)SectorsPerCylinder * SectorSize;
                if ((Data.Length % CylinderBytes) != 0)
                    continue;

                int CylinderCount = (int)(Data.Length / CylinderBytes);
                if ((CylinderCount < 2) || (DirectoryTrack >= CylinderCount))
                    continue;

                var Gat = ReadLinearSector(Data, DirectoryTrack, 0, SectorsPerCylinder);
                if (Gat == null)
                    continue;

                if (!TryHardDiskLayout(Gat, Heads, CylinderCount, DirectoryTrack,
                        out int Granules, out int SectorsPerGranule))
                    continue;

                var Layout = new Layout
                {
                    Variant = Variant.LsDos,
                    EntrySize = 32,
                    GranulesPerTrack = Granules,
                    GranulesPerLump = Granules,
                    SectorsPerGranule = SectorsPerGranule,
                    AllocationSides = 1,
                    ExtentsPerEntry = 5,
                    CountBasis = 1,
                    HasChain = true,
                    LinearHit = false,
                    SystemTableOffset = 0,
                    SystemFileCount = 0,
                    SystemUsesSectorCounts = false
                };

                int EntrySectors = Math.Min(SectorsPerCylinder - 2, 32);
                var Source = new LinearSectorSource(Data, SectorsPerCylinder);
                var Entries = ReadDirectoryEntries(Source, DirectoryTrack, EntrySectors,
                    Layout, out int Primaries);
                var Hit = ReadLinearSector(Data, DirectoryTrack, 1, SectorsPerCylinder);
                if (Hit == null)
                    continue;

                int Matches = CountHashMatches(Entries, Layout, Hit);
                if ((Primaries < 1) || (Matches != Primaries))
                    continue;

                Image = new ParsedImage
                {
                    Source = Source,
                    SectorsPerTrack = SectorsPerCylinder,
                    CylinderCount = CylinderCount,
                    PhysicalSides = 1,
                    AllocationSides = 1,
                    DirectoryTrack = DirectoryTrack,
                    DirectoryEntrySectors = EntrySectors,
                    Layout = Layout,
                    Entries = Entries
                };
                return true;
            }

            return false;
        }

        private static bool TryHardDiskLayout(byte[] Gat, int Heads, int CylinderCount,
            int DirectoryTrack, out int Granules, out int SectorsPerGranule)
        {
            Granules = 0;
            SectorsPerGranule = 0;
            int SectorsPerCylinder = Heads * 32;

            if ((Gat[0] & 0x01) == 0)
                return false;

            bool HasMediaData = (Gat[0xF5] == 3) && (Gat[0xF6] == (byte)'R') &&
                (Gat[0xF7] == (byte)'S') && (Gat[0xF8] == (byte)'H');

            if (HasMediaData)
            {
                // Each logical cylinder would be two physical ones; not supported.
                if (((Gat[0xFA] & 0x20) != 0) || ((Gat[0xCD] & 0x20) != 0))
                    return false;

                int HeadCount = (Gat[0xFD] >> 5) + 1;
                int SectorsPerTrack = (Gat[0xFD] & 0x1F) + 1;
                Granules = (Gat[0xFE] >> 5) + 1;
                SectorsPerGranule = (Gat[0xFE] & 0x1F) + 1;
                int PartitionCylinders = Gat[0xFC] + 1;

                // The volume is already offset to the partition's first sector, so
                // the media block's start cylinder/head (0xF9/0xFA/0xFB) are
                // physical hints that only the HDV container can check.
                if ((HeadCount != Heads) || (SectorsPerTrack != 32))
                    return false;
                if ((PartitionCylinders != CylinderCount) || (Gat[0xFF] != DirectoryTrack))
                    return false;
                if ((Granules < 1) || (Granules > 8))
                    return false;
                if ((long)Granules * SectorsPerGranule != SectorsPerCylinder)
                    return false;
            }
            else
            {
                if ((Gat[0xCD] & 0x20) != 0)
                    return false;
                if (Gat[0xCC] + 35 != CylinderCount)
                    return false;

                byte Version = Gat[0xCB];
                if ((Version >= 0x50) && (Version <= 0x63))
                    Granules = (Gat[0xCD] & 0x07) + 1;
                else if ((Version >= 0x31) && (Version <= 0x35))
                    Granules = Heads;
                else
                    return false;

                if ((Granules < 1) || (Granules > 8))
                    return false;
                if ((SectorsPerCylinder % Granules) != 0)
                    return false;
                SectorsPerGranule = SectorsPerCylinder / Granules;
            }

            int Full = (1 << Granules) - 1;
            return (Gat[DirectoryTrack] & Full) == Full;
        }

        private static byte[] ReadLinearSector(byte[] Data, int Cylinder, int Sector,
            int SectorsPerCylinder)
        {
            long Offset = ((long)Cylinder * SectorsPerCylinder + Sector) * SectorSize;
            if ((Offset < 0) || (Offset + SectorSize > Data.Length))
                return null;

            var Result = new byte[SectorSize];
            Array.Copy(Data, Offset, Result, 0, SectorSize);
            return Result;
        }

        private static List<Layout> CandidateLayouts(int SectorBase, int SectorsPerTrack,
            byte[] Gat, int AllocationSides, int CylinderCount)
        {
            var Result = new List<Layout>();

            if (SectorBase == 0)
            {
                int Granules = SectorsPerTrack == 18 ? 3 : SectorsPerTrack == 10 ? 2 : 0;
                if (Granules == 0)
                    return Result;
                int GranulesPerLump = Granules * AllocationSides;
                int Mask = (0xFF << GranulesPerLump) & 0xFF;
                if (!HighBitsMatch(Gat, Mask, true, CylinderCount))
                    return Result;

                Result.Add(new Layout
                {
                    Variant = Variant.LsDos,
                    EntrySize = 32,
                    GranulesPerTrack = Granules,
                    GranulesPerLump = GranulesPerLump,
                    SectorsPerGranule = SectorsPerTrack / Granules,
                    AllocationSides = AllocationSides,
                    ExtentsPerEntry = 5,
                    CountBasis = 1,
                    HasChain = true,
                    LinearHit = false,
                    SystemTableOffset = 0,
                    SystemFileCount = 0,
                    SystemUsesSectorCounts = false
                });
                return Result;
            }

            if (AllocationSides != 1)
                return Result;

            int Granules27 = SectorsPerTrack == 18 ? 6 : SectorsPerTrack == 10 ? 5 : 0;
            if (Granules27 == 0)
                return Result;
            int Mask27 = (0xFF << Granules27) & 0xFF;
            if (!HighBitsMatch(Gat, Mask27, false, CylinderCount))
                return Result;

            int SectorsPerGranule = SectorsPerTrack / Granules27;
            Result.Add(new Layout
            {
                Variant = Variant.TrsDos13,
                EntrySize = 48,
                GranulesPerTrack = Granules27,
                GranulesPerLump = Granules27,
                SectorsPerGranule = SectorsPerGranule,
                AllocationSides = 1,
                ExtentsPerEntry = 13,
                CountBasis = 0,
                HasChain = false,
                LinearHit = true,
                SystemTableOffset = 0xE0,
                SystemFileCount = 15,
                SystemUsesSectorCounts = false
            });
            Result.Add(new Layout
            {
                Variant = Variant.TrsDos27,
                EntrySize = 32,
                GranulesPerTrack = Granules27,
                GranulesPerLump = Granules27,
                SectorsPerGranule = SectorsPerGranule,
                AllocationSides = 1,
                ExtentsPerEntry = 5,
                CountBasis = 0,
                HasChain = true,
                LinearHit = true,
                SystemTableOffset = 0xD0,
                SystemFileCount = 24,
                SystemUsesSectorCounts = true
            });
            return Result;
        }

        private static bool HighBitsMatch(byte[] Gat, int Mask, bool Set, int CylinderCount)
        {
            for (int Cylinder = 0; Cylinder < CylinderCount; Cylinder++)
            {
                bool Matches = Set
                    ? (Gat[Cylinder] & Mask) == Mask
                    : (Gat[Cylinder] & Mask) == 0;
                if (!Matches)
                    return false;
            }
            return true;
        }

        private static bool CheckLayout(Layout Layout, byte[] Boot, byte[] Gat,
            int DirectoryTrack, int CylinderCount)
        {
            int Full = (1 << Layout.GranulesPerLump) - 1;
            if ((Gat[0] & 0x01) == 0)
                return false;
            if ((Gat[DirectoryTrack] & Full) != Full)
                return false;

            if (Layout.Variant == Variant.LsDos)
            {
                int Reported = Gat[GatCylinderCountOffset] + 35;
                if ((Reported < CylinderCount) || (Reported > 96))
                    return false;
                return true;
            }

            if (Layout.Variant == Variant.TrsDos13)
            {
                if ((Boot == null) || (Boot[0] != 0xFE) || (Boot[1] != DirectoryTrack))
                    return false;
            }

            // Both 1.3 and 2.7 keep a system-file table in the HIT, ending in
            // an FF FF slot at the table's last position.
            return true;
        }

        private static Dictionary<int, byte[]> ReadDirectoryEntries(
            ITrsdosSectorSource Source, int Cylinder, int EntrySectors,
            Layout Layout, out int Primaries)
        {
            var Entries = new Dictionary<int, byte[]>();
            Primaries = 0;
            int PerSector = SectorSize / Layout.EntrySize;

            for (int Block = 0; Block < EntrySectors; Block++)
            {
                var Data = Source.ReadSector(Cylinder, 0, Block + 2);
                if (Data == null)
                    continue;

                for (int Index = 0; Index < PerSector; Index++)
                {
                    int Offset = Index * Layout.EntrySize;
                    if (Offset + Layout.EntrySize > Data.Length)
                        break;
                    var Entry = new byte[Layout.EntrySize];
                    Array.Copy(Data, Offset, Entry, 0, Layout.EntrySize);
                    // 1.3 and 2.7 index the HIT by the linear slot; the 2.3
                    // family uses the DEC.
                    int Key = Layout.LinearHit
                        ? Block * PerSector + Index
                        : (Index << 5) | Block;
                    Entries[Key] = Entry;
                    if (IsPrimaryEntry(Entry, Layout.EntrySize))
                        Primaries++;
                }
            }
            return Entries;
        }

        private static int CountHashMatches(Dictionary<int, byte[]> Entries, Layout Layout, byte[] Hit)
        {
            int Matches = 0;
            foreach (var Pair in Entries)
            {
                if (!IsPrimaryEntry(Pair.Value, Layout.EntrySize))
                    continue;
                if (Hit[Pair.Key] == HashEntryName(Pair.Value))
                    Matches++;
            }
            return Matches;
        }

        private static bool TryReadTracks(byte[] Data,
            out Dictionary<int, byte[]>[] Tracks, out int TrackCount,
            out int CylinderCount, out int PhysicalSides,
            out int SectorBase, out int SectorsPerTrack)
        {
            Tracks = null;
            TrackCount = 0;
            CylinderCount = 0;
            PhysicalSides = 1;
            SectorBase = 0;
            SectorsPerTrack = 0;

            if ((Data == null) || (Data.Length < HeaderSize + TrackHeaderSize))
                return false;

            CylinderCount = Data[1];
            PhysicalSides = (Data[4] & 0x10) != 0 ? 1 : 2;
            TrackCount = CylinderCount * PhysicalSides;
            int TrackLength = ReadLe16(Data, 2);
            if ((CylinderCount <= 0) || (CylinderCount > 100) || (TrackCount > 255) ||
                (TrackLength < TrackHeaderSize + SectorSize))
                return false;

            // Some images are trimmed by a track or two at the end, which the
            // reference tools tolerate; read what is present and leave the
            // rest empty.
            int PresentTracks = (int)Math.Min(TrackCount,
                (Data.Length - HeaderSize) / TrackLength);
            if (PresentTracks <= 0)
                return false;

            Tracks = new Dictionary<int, byte[]>[TrackCount];
            for (int Track = 0; Track < TrackCount; Track++)
                Tracks[Track] = Track < PresentTracks
                    ? ReadTrack(Data, HeaderSize + Track * TrackLength, TrackLength)
                    : new Dictionary<int, byte[]>();

            // TRSDOS 2.7DD's single-density boot track holds no 256-byte
            // sectors, so probe the first track that does.
            Dictionary<int, byte[]> Probe = null;
            for (int Track = 0; Track < TrackCount; Track++)
                if (Tracks[Track].Count > 0)
                {
                    Probe = Tracks[Track];
                    break;
                }
            if (Probe == null)
                return false;

            // TRSDOS 1.3 and 2.7 record 1-based sector numbers; the 2.3
            // family uses zero-based numbers.
            if (Probe.ContainsKey(0))
                SectorBase = 0;
            else if (Probe.ContainsKey(1))
                SectorBase = 1;
            else
                return false;

            int MaxSector = 0;
            foreach (int Sector in Probe.Keys)
                if (Sector > MaxSector)
                    MaxSector = Sector;
            SectorsPerTrack = MaxSector - SectorBase + 1;
            return (SectorsPerTrack == 10) || (SectorsPerTrack == 18);
        }

        private static Dictionary<int, byte[]> ReadTrack(byte[] Data, int TrackBase, int TrackLength)
        {
            var Result = new Dictionary<int, byte[]>();
            int TrackEnd = TrackBase + TrackLength;

            for (int Pointer = 0; Pointer < TrackHeaderSize / 2; Pointer++)
            {
                int IdamOffset = ReadLe16(Data, TrackBase + Pointer * 2) & 0x3FFF;
                int Idam = TrackBase + IdamOffset;
                if ((IdamOffset == 0) || (Idam + 7 > TrackEnd) || (Data[Idam] != 0xFE))
                    continue;

                int Sector = Data[Idam + 3];
                int SizeCode = Data[Idam + 4];
                if ((Sector < 0) || (Sector >= 64) || (SizeCode > 3))
                    continue;

                int Size = 128 << SizeCode;
                int DataMark = FindDataMark(Data, Idam + 7, Math.Min(TrackEnd, Idam + 7 + 128));
                if ((DataMark < 0) || (DataMark + 1 + Size > TrackEnd))
                    continue;

                if (Size != SectorSize)
                    continue;

                var SectorData = new byte[Size];
                Array.Copy(Data, DataMark + 1, SectorData, 0, Size);
                if (!Result.ContainsKey(Sector))
                    Result[Sector] = SectorData;
            }

            return Result;
        }

        private static int FindDataMark(byte[] Data, int Start, int End)
        {
            for (int Offset = Start; Offset < End; Offset++)
            {
                int Value = Data[Offset];
                if ((Value == 0xFA) || (Value == 0xF9) ||
                    (Value == 0xFB) || (Value == 0xF8))
                    return Offset;
            }
            return -1;
        }

        /// <summary>
        /// The one-byte HIT hash of an 11-byte padded TRSDOS name: XOR the
        /// character with the running hash and rotate the byte left.
        /// </summary>
        public static byte HashName(byte[] Name)
        {
            int Hash = 0;
            for (int I = 0; I < 11; I++)
            {
                Hash ^= Name[I];
                Hash = ((Hash << 1) | (Hash >> 7)) & 0xFF;
            }
            return (byte)(Hash == 0 ? 1 : Hash);
        }

        private static byte HashEntryName(byte[] Entry)
        {
            var Name = new byte[11];
            Array.Copy(Entry, 5, Name, 0, 11);
            return HashName(Name);
        }

        private void AddSystemFiles()
        {
            // TRSDOS 1.3 and 2.7 have no directory entries for their system
            // files: the HIT sector holds one two-byte slot per file.
            var Hit = Source.ReadSector(DirectoryTrack, 0, HitSector);
            if (Hit == null)
                return;

            int DirectoryStart = DirectoryTrack * GranulesPerLump;
            var Starts = new List<(int Index, int Start, int Count, int Sectors)>();
            for (int Index = 0; Index < L.SystemFileCount; Index++)
            {
                int Offset = L.SystemTableOffset + Index * 2;
                int GranuleByte = Hit[Offset];
                int Cylinder = Hit[Offset + 1];
                if ((GranuleByte == 0xFF) && (Cylinder == 0xFF))
                    continue;

                int Count;
                int Sectors = 0;
                if (L.SystemUsesSectorCounts)
                {
                    Sectors = GranuleByte & 0x1F;
                    if ((Cylinder == 0xFF) || (Sectors == 0))
                        continue;
                    Count = (Sectors + SectorsPerGranule - 1) / SectorsPerGranule;
                }
                else
                {
                    Count = GranuleByte & 0x1F;
                    if (Count == 0)
                        continue;
                }

                int GranuleOffset = (GranuleByte >> 5) & 0x07;
                if ((GranuleOffset >= GranulesPerLump) || (Cylinder >= CylinderCount))
                    continue;

                int Start = Cylinder * GranulesPerLump + GranuleOffset;
                if ((Start >= DirectoryStart) && (Start < DirectoryStart + GranulesPerLump))
                    continue;
                Starts.Add((Index, Start, Count, Sectors));
            }

            var Boundaries = new List<int> { DirectoryStart };
            foreach (var Start in Starts)
                Boundaries.Add(Start.Start);

            var Used = new HashSet<int>();
            foreach (var File in Files.Values)
                foreach (var Extent in File.Extents)
                {
                    int Linear = Extent.Cylinder * GranulesPerLump + Extent.GranuleOffset;
                    for (int Granule = 0; Granule < Extent.GranuleCount; Granule++)
                        Used.Add(Linear + Granule);
                }

            foreach (var Start in Starts)
            {
                int End = Start.Start + Start.Count;
                foreach (int Boundary in Boundaries)
                    if ((Boundary > Start.Start) && (Boundary < End))
                        End = Boundary;
                if (End <= Start.Start)
                    continue;

                bool Overlaps = false;
                for (int Granule = Start.Start; Granule < End; Granule++)
                    if (Used.Contains(Granule))
                        Overlaps = true;
                if (Overlaps)
                    continue;

                int Sectors = (End - Start.Start) * SectorsPerGranule;
                if (L.SystemUsesSectorCounts && (Start.Sectors > 0))
                    Sectors = Math.Min(Sectors, Start.Sectors);

                string Name = "SYS" + Start.Index + ".SYS";
                if (Files.ContainsKey(Name))
                    continue;

                var File = new FileEntry
                {
                    Name = Name,
                    Path = Name,
                    Size = (uint)(Sectors * SectorSize),
                    Mode = 0x124u,
                    Raw = Array.Empty<byte>(),
                    Extents = new List<Extent>
                    {
                        new Extent(Start.Start / GranulesPerLump,
                            Start.Start % GranulesPerLump, End - Start.Start)
                    }
                };
                Files[Name] = File;
                Root.Children.Add(new Node
                {
                    Name = File.Name,
                    Path = File.Path,
                    Type = FilesystemItemType.File,
                    Size = File.Size,
                    Mode = File.Mode,
                    File = File
                });
            }
        }

        private static string DecodeField(byte[] Data, int Offset, int Length)
        {
            var Chars = new char[Length];
            for (int I = 0; I < Length; I++)
                Chars[I] = (char)(Data[Offset + I] & 0x7F);
            return new string(Chars).TrimEnd(' ');
        }

        private Node Find(string Path)
        {
            var Key = Normalize(Path);
            if (Key.Length == 0)
                return Root;
            foreach (var Child in Root.Children)
            {
                if (String.Equals(Child.Path, Key, StringComparison.Ordinal))
                    return Child;
            }
            return null;
        }

        private static bool HasDmkExtension(string SourceName)
        {
            if (String.IsNullOrEmpty(SourceName))
                return false;
            return String.Equals(Path.GetExtension(SourceName), ".dmk",
                StringComparison.OrdinalIgnoreCase);
        }

        private static string Sanitize(string Name) =>
            Name.Replace('/', '_').Replace('\\', '_');

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;

        private static int ReadLe16(byte[] Data, int Offset) =>
            Data[Offset] | (Data[Offset + 1] << 8);
    }
}
