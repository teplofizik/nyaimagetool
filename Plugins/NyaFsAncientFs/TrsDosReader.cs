using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.IO;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for the TRSDOS 2.3 family (TRSDOS 2.3, TRSDOS 6, LDOS 5 and
    /// LS-DOS 6) on TRS-80 DMK images. Tracks hold 18 double-density sectors
    /// of 256 bytes, data is allocated in granules of 6 sectors (3 per
    /// cylinder), directory cylinder 20 holds the GAT in sector 0, the HIT in
    /// sector 1 and 16 directory sectors of eight 32-byte entries each.
    /// </summary>
    public sealed class TrsDosReader : IFilesystemReader
    {
        private const int HeaderSize = 16;
        private const int TrackHeaderSize = 128;
        private const int SectorSize = 256;
        private const int SectorsPerTrack = 18;
        private const int EntrySize = 32;
        private const int DirectoryFirstSector = 2;
        private const int DirectorySectorCount = 16;
        private const int DefaultDirectoryTrack = 20;
        private const int LegacyDirectoryTrack = 17;
        private const int GatFlagsOffset = 0xCD;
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

        private readonly Dictionary<int, byte[]>[] Tracks;
        private readonly int TrackCount;
        private readonly int GranulesPerTrack;
        private readonly int SectorsPerGranule;
        private readonly int DirectoryTrack;
        private readonly Dictionary<int, byte[]> EntriesByLocator =
            new Dictionary<int, byte[]>();
        private readonly Dictionary<string, FileEntry> Files =
            new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        private readonly Node Root;

        public long VolumeBytes { get; }

        public TrsDosReader(byte[] Data)
        {
            if (!TryReadImage(Data, out Tracks, out TrackCount, out GranulesPerTrack,
                    out SectorsPerGranule, out DirectoryTrack, out EntriesByLocator))
                throw new InvalidOperationException(
                    "Not a supported TRS-80 TRSDOS 2.3/LS-DOS DMK image");

            VolumeBytes = (long)TrackCount * SectorsPerTrack * SectorSize;
            Root = new Node
            {
                Name = "",
                Path = "",
                Type = FilesystemItemType.Directory,
                Mode = 0x1ED
            };

            foreach (var Pair in EntriesByLocator)
            {
                if (!IsPrimaryEntry(Pair.Value))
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
        }

        public static bool TryDetect(byte[] Data, string SourceName)
        {
            if (!HasDmkExtension(SourceName))
                return false;
            if (!TryReadImage(Data, out _, out _, out _, out _, out _, out var Entries))
                return false;

            foreach (var Entry in Entries.Values)
            {
                if (!IsPrimaryEntry(Entry))
                    continue;
                string Name = DecodeField(Entry, 5, 8);
                string Extension = DecodeField(Entry, 13, 3);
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

        private FileEntry BuildFile(byte[] Entry, int Locator)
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

                // Bytes 30-31 of a primary or extended entry link to the next
                // extended directory entry of the same file.
                if (Current[30] != 0xFE)
                    break;

                int Next = Current[31];
                if ((Next == 0xFF) || !EntriesByLocator.TryGetValue(Next, out Current))
                    break;
                CurrentLocator = Next;
            }
            return Result;
        }

        private static uint ReadSize(byte[] Entry)
        {
            int SectorCount = Entry[20] | (Entry[21] << 8);
            int EofOffset = Entry[3];
            int Size = SectorCount * SectorSize + EofOffset;

            // Model I/III/4 count a partly filled last sector in the sector
            // count; byte 3 holds the number of bytes used in that sector.
            if (EofOffset > 0)
                Size -= SectorSize;

            return (uint)(Size > 0 ? Size : 0);
        }

        private static bool IsPrimaryEntry(byte[] Entry)
        {
            int Attr = Entry[0];
            if ((Attr & 0x10) == 0)
                return false;
            if ((Attr & 0x80) != 0)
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
            return Tracks[Track].TryGetValue(Sector, out var Data) ? Data : null;
        }

        private static bool TryReadImage(byte[] Data,
            out Dictionary<int, byte[]>[] Tracks, out int TrackCount,
            out int GranulesPerTrack, out int SectorsPerGranule,
            out int DirectoryTrack, out Dictionary<int, byte[]> Entries)
        {
            Tracks = null;
            TrackCount = 0;
            GranulesPerTrack = 0;
            SectorsPerGranule = 0;
            DirectoryTrack = 0;
            Entries = null;

            if (!TryReadTracks(Data, out Tracks, out TrackCount))
                return false;

            // Build 2.3-family sector-numbered tracks. The boot sector names the
            // directory cylinder in byte 2; TRSDOS 6/LS-DOS 6 use cylinder 20.
            int Candidate = DefaultDirectoryTrack;
            if (Tracks[0].TryGetValue(0, out var Boot) &&
                (Boot[2] >= 0) && (Boot[2] < TrackCount) && HasDirectory(Tracks, Boot[2]))
                Candidate = Boot[2];
            else if (!HasDirectory(Tracks, DefaultDirectoryTrack))
            {
                if (HasDirectory(Tracks, LegacyDirectoryTrack))
                    Candidate = LegacyDirectoryTrack;
                else
                    return false;
            }

            DirectoryTrack = Candidate;

            if (!Tracks[DirectoryTrack].TryGetValue(0, out var Gat) ||
                !Tracks[DirectoryTrack].TryGetValue(HitSector, out var Hit))
                return false;

            int Flags = Gat[GatFlagsOffset];
            int Granules = (Flags & 0x07) + 1;
            bool DoubleSided = (Flags & 0x20) != 0;
            bool DoubleDensity = (Flags & 0x40) != 0;
            if ((Granules < 1) || (Granules > 8) || (SectorsPerTrack % Granules != 0) ||
                DoubleSided || !DoubleDensity)
                return false;

            // The GAT marks unused high bits above the granules-per-cylinder
            // count: that is the 2.3 family's fingerprint, while TRSDOS 1.3
            // leaves them clear.
            int Mask = (0xFF << Granules) & 0xFF;
            for (int Cylinder = 0; Cylinder < TrackCount; Cylinder++)
            {
                if ((Gat[Cylinder] & Mask) != Mask)
                    return false;
            }

            int ReportedCylinders = Gat[GatCylinderCountOffset] + 35;
            if ((ReportedCylinders < TrackCount) || (ReportedCylinders > 96))
                return false;

            int Sectors = SectorsPerTrack / Granules;
            var Found = new Dictionary<int, byte[]>();
            int HashMatches = 0;

            for (int Sector = DirectoryFirstSector;
                 Sector < DirectoryFirstSector + DirectorySectorCount; Sector++)
            {
                if (!Tracks[DirectoryTrack].TryGetValue(Sector, out var DirectorySector))
                    continue;

                for (int Index = 0; Index < SectorsPerTrack; Index++)
                {
                    int Offset = Index * EntrySize;
                    if (Offset + EntrySize > DirectorySector.Length)
                        break;

                    var Entry = new byte[EntrySize];
                    Array.Copy(DirectorySector, Offset, Entry, 0, EntrySize);
                    int Locator = (Index << 5) | (Sector - DirectoryFirstSector);
                    Found[Locator] = Entry;

                    if (IsPrimaryEntry(Entry) && (Hit[Locator] == HashEntryName(Entry)))
                        HashMatches++;
                }
            }

            int Primaries = 0;
            foreach (var Entry in Found.Values)
                if (IsPrimaryEntry(Entry))
                    Primaries++;

            if ((Primaries < 2) || (HashMatches == 0))
                return false;

            GranulesPerTrack = Granules;
            SectorsPerGranule = Sectors;
            Entries = Found;
            return true;
        }

        private static bool TryReadTracks(byte[] Data,
            out Dictionary<int, byte[]>[] Tracks, out int TrackCount)
        {
            Tracks = null;
            TrackCount = 0;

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

            // TRSDOS 1.3 records 1-based sector numbers; only the 2.3 family's
            // zero-based tracks are supported here.
            if (!Tracks[0].ContainsKey(0))
                return false;

            return true;
        }

        private static bool HasDirectory(Dictionary<int, byte[]>[] Tracks, int Track)
        {
            if ((Track < 0) || (Track >= Tracks.Length))
                return false;

            int Entries = 0;
            for (int Sector = DirectoryFirstSector;
                 Sector < DirectoryFirstSector + DirectorySectorCount; Sector++)
            {
                if (!Tracks[Track].TryGetValue(Sector, out var Data))
                    continue;

                for (int Offset = 0; Offset + EntrySize <= Data.Length; Offset += EntrySize)
                {
                    var Entry = new byte[EntrySize];
                    Array.Copy(Data, Offset, Entry, 0, EntrySize);
                    if (IsPrimaryEntry(Entry))
                        Entries++;
                }
            }
            return Entries >= 2;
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
                if ((Data[Offset] == 0xFB) || (Data[Offset] == 0xF8))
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
