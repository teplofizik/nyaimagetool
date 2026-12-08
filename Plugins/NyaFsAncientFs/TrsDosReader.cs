using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.IO;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for the TRS-80 TRSDOS family on DMK images:
    /// TRSDOS 1.3 (1-based sectors, 3-sector granules, 48-byte entries)
    /// and TRSDOS 2.3/6, LDOS 5 and LS-DOS 6 (0-based sectors,
    /// 5-sector granules in single density or 6-sector granules in double
    /// density, 32-byte entries). The directory cylinder comes from the boot
    /// sector (normally 17 or 20); sector 0 holds the GAT, sector 1 the HIT
    /// and the rest of the cylinder the directory.
    /// </summary>
    public sealed class TrsDosReader : IFilesystemReader
    {
        private const int HeaderSize = 16;
        private const int TrackHeaderSize = 128;
        private const int SectorSize = 256;
        private const int GatCylinderCountOffset = 0xCC;
        private const int HitSector = 1;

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

        private sealed class ParsedImage
        {
            public Dictionary<int, byte[]>[] Tracks;
            public int TrackCount;
            public int SectorBase;
            public int SectorsPerTrack;
            public int GranulesPerTrack;
            public int SectorsPerGranule;
            public int EntrySize;
            public int DirectoryTrack;
            public bool Is13;
            public Dictionary<int, byte[]> Entries;
        }

        private readonly Dictionary<int, byte[]>[] Tracks;
        private readonly int TrackCount;
        private readonly int SectorBase;
        private readonly int GranulesPerTrack;
        private readonly int SectorsPerGranule;
        private readonly bool Is13;
        private readonly int DirectoryTrack;
        private readonly Dictionary<int, byte[]> EntriesByLocator =
            new Dictionary<int, byte[]>();
        private readonly Dictionary<string, FileEntry> Files =
            new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        private readonly Node Root;

        public long VolumeBytes { get; }

        public TrsDosReader(byte[] Data)
        {
            if (!TryReadImage(Data, out var Image))
                throw new InvalidOperationException(
                    "Not a supported TRS-80 TRSDOS/LS-DOS DMK image");

            Tracks = Image.Tracks;
            TrackCount = Image.TrackCount;
            SectorBase = Image.SectorBase;
            GranulesPerTrack = Image.GranulesPerTrack;
            SectorsPerGranule = Image.SectorsPerGranule;
            Is13 = Image.Is13;
            DirectoryTrack = Image.DirectoryTrack;
            EntriesByLocator = Image.Entries;
            VolumeBytes = (long)TrackCount * Image.SectorsPerTrack * SectorSize;

            Root = new Node
            {
                Name = "",
                Path = "",
                Type = FilesystemItemType.Directory,
                Mode = 0x1ED
            };

            foreach (var Pair in EntriesByLocator)
            {
                if (!IsPrimaryEntry(Pair.Value, Image.EntrySize))
                    continue;

                var File = BuildFile(Pair.Value, Pair.Key, Image.EntrySize);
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

            if (Is13)
                AddSystemFiles();
        }

        public static bool TryDetect(byte[] Data, string SourceName)
        {
            if (!HasDmkExtension(SourceName))
                return false;
            if (!TryReadImage(Data, out var Image))
                return false;

            if (Image.Is13)
            {
                // TRSDOS 1.3 keeps its system files in the HIT table instead
                // of the directory, so there may be no entries at all. A
                // disk with user entries must agree with at least one HIT
                // hash (or have an unused HIT, as some copiers write it).
                int Primaries = 0;
                int Matches = 0;
                var Hit = Image.Tracks[Image.DirectoryTrack][Image.SectorBase + HitSector];
                foreach (var Pair in Image.Entries)
                {
                    if (!IsPrimaryEntry(Pair.Value, Image.EntrySize))
                        continue;
                    Primaries++;
                    if (Hit[Pair.Key] == HashEntryName(Pair.Value))
                        Matches++;
                }
                if (Primaries > 0 && Matches == 0)
                {
                    for (int I = 0; I < 0xE0; I++)
                        if (Hit[I] != 0)
                            return false;
                }
                return true;
            }

            foreach (var Pair in Image.Entries)
            {
                if (!IsPrimaryEntry(Pair.Value, Image.EntrySize))
                    continue;
                string Name = DecodeField(Pair.Value, 5, 8);
                string Extension = DecodeField(Pair.Value, 13, 3);
                string FullName = Extension.Length == 0 ? Name : Name + "." + Extension;
                if (String.Equals(FullName, "BOOT.SYS", StringComparison.Ordinal) ||
                    String.Equals(FullName, "DIR.SYS", StringComparison.Ordinal))
                    return true;
            }
            return false;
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

        private void AddSystemFiles()
        {
            // TRSDOS 1.3 has no directory entries for SYS0..SYS14: their
            // extents live in the HIT sector at 0xE0, one pair per file.
            if (!Tracks[DirectoryTrack].TryGetValue(SectorBase + HitSector, out var Hit))
                return;

            int DirectoryStart = DirectoryTrack * GranulesPerTrack;
            var Starts = new List<(int Index, int Start, int Count)>();
            for (int Index = 0; Index < 15; Index++)
            {
                int GranuleByte = Hit[0xE0 + Index * 2];
                int Cylinder = Hit[0xE0 + Index * 2 + 1];
                if ((GranuleByte == 0xFF) && (Cylinder == 0xFF))
                    continue;

                int Count = GranuleByte & 0x1F;
                int Offset = (GranuleByte >> 5) & 0x07;
                if ((Count == 0) || (Offset >= GranulesPerTrack) || (Cylinder >= TrackCount))
                    continue;

                int Start = Cylinder * GranulesPerTrack + Offset;
                if ((Start >= DirectoryStart) && (Start < DirectoryStart + GranulesPerTrack))
                    continue;
                Starts.Add((Index, Start, Count));
            }

            // A system file runs until the next system file or the directory
            // starts, whichever comes first (as TRSDOS itself treats them).
            var Boundaries = new List<int> { DirectoryStart };
            foreach (var Start in Starts)
                Boundaries.Add(Start.Start);

            var Used = new HashSet<int>();
            foreach (var File in Files.Values)
                foreach (var Extent in File.Extents)
                {
                    int Linear = Extent.Cylinder * GranulesPerTrack + Extent.GranuleOffset;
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

                string Name = "SYS" + Start.Index + ".SYS";
                if (Files.ContainsKey(Name))
                    continue;

                var File = new FileEntry
                {
                    Name = Name,
                    Path = Name,
                    Size = (uint)((End - Start.Start) * SectorsPerGranule * SectorSize),
                    Mode = 0x124u,
                    Raw = Array.Empty<byte>(),
                    Extents = new List<Extent>
                    {
                        new Extent(Start.Start / GranulesPerTrack,
                            Start.Start % GranulesPerTrack, End - Start.Start)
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

        private FileEntry BuildFile(byte[] Entry, int Locator, int EntrySize)
        {
            var Name = DecodeField(Entry, 5, 8);
            var Extension = DecodeField(Entry, 13, 3);
            if (Name.Length == 0)
                return null;

            var FullName = Extension.Length == 0 ? Name : Name + "." + Extension;
            int Level = Entry[0] & 0x07;
            uint Mode = Level >= 5 ? 0x124u : 0x1A4u;

            return new FileEntry
            {
                Name = Sanitize(FullName),
                Path = Sanitize(FullName),
                Size = ReadSize(Entry),
                Mode = Mode,
                Raw = Entry,
                Extents = ReadExtents(Entry, Locator)
            };
        }

        private byte[] ReadFile(FileEntry File)
        {
            var Result = new byte[File.Size];
            int Written = 0;

            foreach (var Extent in File.Extents)
            {
                int Linear = Extent.Cylinder * GranulesPerTrack + Extent.GranuleOffset;
                for (int Granule = 0; (Granule < Extent.GranuleCount) && (Written < Result.Length);
                     Granule++)
                {
                    int Index = Linear + Granule;
                    int Track = Index / GranulesPerTrack;
                    int GranuleInTrack = Index % GranulesPerTrack;
                    if (Track >= TrackCount)
                        break;

                    int FirstSector = GranuleInTrack * SectorsPerGranule;
                    for (int SectorOffset = 0;
                         (SectorOffset < SectorsPerGranule) && (Written < Result.Length);
                         SectorOffset++)
                    {
                        var Data = ReadSector(Track, FirstSector + SectorOffset);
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
            if (Is13)
            {
                for (int Index = 0; Index < 13; Index++)
                {
                    int Offset = 22 + Index * 2;
                    int Cylinder = Entry[Offset];
                    int Info = Entry[Offset + 1];
                    if (Cylinder == 0xFF)
                        break;

                    int Count = Info & 0x1F;
                    if (Count == 0)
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
                bool Extended = (Current[0] & 0x80) != 0;
                int Limit = Extended ? 4 : 5;
                for (int Index = 0; Index < Limit; Index++)
                {
                    int Offset = 22 + Index * 2;
                    int Cylinder = Current[Offset];
                    int Info = Current[Offset + 1];
                    if ((Cylinder == 0xFF) || (Cylinder == 0xFE))
                        break;

                    Result.Add(new Extent(Cylinder, (Info >> 5) & 0x07,
                        (Info & 0x1F) + 1));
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

            if (Is13)
                return (uint)(Size > 0 ? Size : 0);

            // The 2.3 family counts a partly filled last sector in the
            // sector count; byte 3 holds the bytes used in that sector.
            if (EofOffset > 0)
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

        private byte[] ReadSector(int Track, int Sector)
        {
            if ((Track < 0) || (Track >= TrackCount))
                return null;
            return Tracks[Track].TryGetValue(Sector + SectorBase, out var Data) ? Data : null;
        }

        private static bool TryReadImage(byte[] Data, out ParsedImage Image)
        {
            Image = null;

            if (!TryReadTracks(Data, out var Tracks, out int TrackCount,
                    out int SectorBase, out int SectorsPerTrack))
                return false;

            var Candidates = new List<int>();
            byte[] Boot = null;
            if (Tracks[0].TryGetValue(SectorBase, out var BootSector))
            {
                Boot = BootSector;
                int Named = SectorBase == 0 ? Boot[2] : Boot[1];
                if ((Named >= 0) && (Named < TrackCount))
                    Candidates.Add(Named);
            }
            if ((SectorsPerTrack == 18) && !Candidates.Contains(20))
                Candidates.Add(20);
            if (!Candidates.Contains(17))
                Candidates.Add(17);

            foreach (int DirectoryTrack in Candidates)
            {
                if (!Tracks[DirectoryTrack].TryGetValue(SectorBase, out var Gat) ||
                    !Tracks[DirectoryTrack].TryGetValue(SectorBase + HitSector, out var Hit))
                    continue;

                if (!DetectVariant(Gat, SectorsPerTrack, SectorBase,
                        out bool Is13, out int GranulesPerTrack, out int SectorsPerGranule,
                        out int EntrySize))
                    continue;

                if (Is13)
                {
                    // TRSDOS 1.3's boot sector starts with FE <dir track>,
                    // the boot granule is allocated, the directory fills its
                    // cylinder and the system-file table ends with FFFF.
                    if ((Boot == null) || (Boot[0] != 0xFE) || (Boot[1] != DirectoryTrack))
                        continue;
                    if ((Gat[0] & 0x01) == 0)
                        continue;
                    if (Gat[DirectoryTrack] != ((1 << GranulesPerTrack) - 1))
                        continue;
                    if ((Hit[0xFE] != 0xFF) || (Hit[0xFF] != 0xFF))
                        continue;
                }
                else
                {
                    int Reported = Gat[GatCylinderCountOffset] + 35;
                    if ((Reported < 35) || (Reported > 96))
                        continue;
                }

                var Entries = ReadDirectoryEntries(Tracks[DirectoryTrack], SectorBase,
                    SectorsPerTrack, EntrySize, Is13, out int Primaries);
                if ((Primaries < 2) && !Is13)
                    continue;

                Image = new ParsedImage
                {
                    Tracks = Tracks,
                    TrackCount = TrackCount,
                    SectorBase = SectorBase,
                    SectorsPerTrack = SectorsPerTrack,
                    GranulesPerTrack = GranulesPerTrack,
                    SectorsPerGranule = SectorsPerGranule,
                    EntrySize = EntrySize,
                    DirectoryTrack = DirectoryTrack,
                    Is13 = Is13,
                    Entries = Entries
                };
                return true;
            }

            return false;
        }

        private static bool DetectVariant(byte[] Gat, int SectorsPerTrack, int SectorBase,
            out bool Is13, out int GranulesPerTrack, out int SectorsPerGranule, out int EntrySize)
        {
            Is13 = false;
            GranulesPerTrack = 0;
            SectorsPerGranule = 0;
            EntrySize = 0;

            int Granules23 = SectorsPerTrack == 18 ? 3 : SectorsPerTrack == 10 ? 2 : 0;
            int Granules13 = SectorsPerTrack == 18 ? 6 : SectorsPerTrack == 10 ? 5 : 0;
            if ((Granules23 == 0) || (Granules13 == 0))
                return false;

            int Mask23 = (0xFF << Granules23) & 0xFF;
            int Mask13 = (0xFF << Granules13) & 0xFF;
            bool HighSet = true;
            bool HighClear = true;
            for (int Cylinder = 0; Cylinder < 40; Cylinder++)
            {
                if ((Gat[Cylinder] & Mask23) != Mask23)
                    HighSet = false;
                if ((Gat[Cylinder] & Mask13) != 0)
                    HighClear = false;
            }

            if (SectorBase == 1)
            {
                if (!HighClear)
                    return false;
                Is13 = true;
                GranulesPerTrack = Granules13;
                SectorsPerGranule = SectorsPerTrack / Granules13;
                EntrySize = 48;
                return true;
            }

            if (!HighSet)
                return false;
            Is13 = false;
            GranulesPerTrack = Granules23;
            SectorsPerGranule = SectorsPerTrack / Granules23;
            EntrySize = 32;
            return true;
        }

        private static bool TryReadTracks(byte[] Data,
            out Dictionary<int, byte[]>[] Tracks, out int TrackCount,
            out int SectorBase, out int SectorsPerTrack)
        {
            Tracks = null;
            TrackCount = 0;
            SectorBase = 0;
            SectorsPerTrack = 0;

            if ((Data == null) || (Data.Length < HeaderSize + TrackHeaderSize))
                return false;

            TrackCount = Data[1];
            int TrackLength = ReadLe16(Data, 2);
            if ((TrackCount <= 0) || (TrackCount > 100) ||
                (TrackLength < TrackHeaderSize + SectorSize))
                return false;
            if (Data.Length < HeaderSize + (long)TrackCount * TrackLength)
                return false;

            Tracks = new Dictionary<int, byte[]>[TrackCount];
            for (int Track = 0; Track < TrackCount; Track++)
            {
                Tracks[Track] = ReadTrack(Data, HeaderSize + Track * TrackLength, TrackLength);
                if (Tracks[Track].Count == 0)
                    return false;
            }

            // TRSDOS 1.3 records 1-based sector numbers; the 2.3 family uses
            // zero-based numbers.
            if (Tracks[0].ContainsKey(0))
                SectorBase = 0;
            else if (Tracks[0].ContainsKey(1))
                SectorBase = 1;
            else
                return false;

            int MaxSector = 0;
            foreach (int Sector in Tracks[0].Keys)
                if (Sector > MaxSector)
                    MaxSector = Sector;
            SectorsPerTrack = MaxSector - SectorBase + 1;
            return (SectorsPerTrack == 10) || (SectorsPerTrack == 18);
        }

        private static Dictionary<int, byte[]> ReadDirectoryEntries(
            Dictionary<int, byte[]> Track, int SectorBase, int SectorsPerTrack,
            int EntrySize, bool Is13, out int Primaries)
        {
            var Entries = new Dictionary<int, byte[]>();
            Primaries = 0;
            int PerSector = SectorSize / EntrySize;

            for (int Sector = 2; Sector < SectorsPerTrack; Sector++)
            {
                if (!Track.TryGetValue(SectorBase + Sector, out var Data))
                    continue;

                for (int Index = 0; Index < PerSector; Index++)
                {
                    int Offset = Index * EntrySize;
                    if (Offset + EntrySize > Data.Length)
                        break;
                    var Entry = new byte[EntrySize];
                    Array.Copy(Data, Offset, Entry, 0, EntrySize);
                    // TRSDOS 1.3's HIT is indexed by the linear slot (five
                    // entries per sector); the 2.3 family uses the DEC.
                    int Key = Is13
                        ? (Sector - 2) * PerSector + Index
                        : (Index << 5) | (Sector - 2);
                    Entries[Key] = Entry;
                    if (IsPrimaryEntry(Entry, EntrySize))
                        Primaries++;
                }
            }
            return Entries;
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
