using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.IO;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for NEWDOS/80 (and NEWDOS/86/90, G-DOS) floppy images. NEWDOS/80
    /// uses TRSDOS 2.3's 32-byte directory entries, but allocates in 5-sector
    /// granules and PDRIVE-defined "lumps" that can span both sides of a
    /// cylinder, so it needs its own layout instead of the TRSDOS reader.
    /// </summary>
    public sealed class Newdos80Reader : IFilesystemReader
    {
        private const int HeaderSize = 16;
        private const int TrackHeaderSize = 128;
        private const int SectorSize = 256;
        private const int GranuleSectors = 5;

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
            public readonly int Lump;
            public readonly int GranuleOffset;
            public readonly int GranuleCount;

            public Extent(int Lump, int GranuleOffset, int GranuleCount)
            {
                this.Lump = Lump;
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

        private sealed class Parsed
        {
            public Dictionary<int, byte[]>[] Tracks;
            public int PhysicalSides;
            public int CylinderCount;
            public int SectorsPerTrack;
            public int SectorsPerCylinder;
            public int SectorsPerGranule;
            public int GranulesPerLump;
            public int DataStartSector;
            public int DirectorySector;
            public int DirectorySectors;
            public Dictionary<int, byte[]> Entries;
        }

        private readonly Dictionary<int, byte[]>[] Tracks;
        private readonly int PhysicalSides;
        private readonly int CylinderCount;
        private readonly int SectorsPerTrack;
        private readonly int SectorsPerCylinder;
        private readonly int SectorsPerGranule;
        private readonly int GranulesPerLump;
        private readonly int DataStartSector;
        private readonly Dictionary<int, byte[]> EntriesByDec =
            new Dictionary<int, byte[]>();
        private readonly Dictionary<string, FileEntry> Files =
            new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        private readonly Node Root;

        public long VolumeBytes { get; }

        private Newdos80Reader(Parsed Image)
        {
            Tracks = Image.Tracks;
            PhysicalSides = Image.PhysicalSides;
            CylinderCount = Image.CylinderCount;
            SectorsPerTrack = Image.SectorsPerTrack;
            SectorsPerCylinder = Image.SectorsPerCylinder;
            SectorsPerGranule = Image.SectorsPerGranule;
            GranulesPerLump = Image.GranulesPerLump;
            DataStartSector = Image.DataStartSector;
            EntriesByDec = Image.Entries;
            VolumeBytes = (long)CylinderCount * SectorsPerCylinder * SectorSize;

            Root = new Node
            {
                Name = "",
                Path = "",
                Type = FilesystemItemType.Directory,
                Mode = 0x1ED
            };

            foreach (var Pair in EntriesByDec)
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

        public static bool TryRead(byte[] Data, out Newdos80Reader Reader)
        {
            Reader = null;
            if (!TryParse(Data, out var Image))
                return false;
            Reader = new Newdos80Reader(Image);
            return true;
        }

        public static bool TryDetect(byte[] Data, string SourceName)
        {
            if (String.IsNullOrEmpty(SourceName))
                return false;

            if (String.Equals(Path.GetExtension(SourceName), ".dmk",
                    StringComparison.OrdinalIgnoreCase))
                return TryRead(Data, out _);

            return TryReadHardDisk(Data, SourceName, out _);
        }

        /// <summary>
        /// Read a NEWDOS/80 hard disk partition: one head presented as a linear
        /// volume of 32-sector tracks. The granules per lump and lump count come
        /// from the partition's PDRIVE slot; the container passes them in
        /// <paramref name="SourceName"/> as <c>newdos80:spg=N:gpl=N</c>. Without
        /// that hint the layout is inferred, preferring the usual 8 granules per
        /// lump.
        /// </summary>
        public static bool TryReadHardDisk(byte[] Data, string SourceName,
            out Newdos80Reader Reader)
        {
            Reader = null;
            if (TryParseHint(SourceName, out int SectorsPerGranule, out int GranulesPerLump))
                return TryReadHardDisk(Data, SectorsPerGranule, GranulesPerLump, out Reader);

            // No hint: try the largest granules-per-lump first, since real
            // NEWDOS/80 hard disks use 8. The same lump size can match several
            // (spg, gpl) pairs otherwise.
            for (int Gpl = 8; Gpl >= 1; Gpl--)
                for (int Spg = 1; Spg <= 32; Spg++)
                    if (TryReadHardDisk(Data, Spg, Gpl, out Reader))
                        return true;

            return false;
        }

        public static bool TryReadHardDisk(byte[] Data, int SectorsPerGranule,
            int GranulesPerLump, out Newdos80Reader Reader)
        {
            Reader = null;
            if ((Data == null) || ((Data.Length % SectorSize) != 0) ||
                (SectorsPerGranule < 1) || (SectorsPerGranule > 32) ||
                (GranulesPerLump < 1) || (GranulesPerLump > 8))
                return false;

            int CylinderCount = Data.Length / (32 * SectorSize);
            if ((CylinderCount < 1) || (CylinderCount > 1024) ||
                (Data.Length != CylinderCount * 32 * SectorSize))
                return false;

            var Boot = ReadLinear(Data, 0);
            if ((Boot == null) || (Boot[0] != 0x00) || (Boot[1] != 0xFE))
                return false;

            int TotalSectors = CylinderCount * 32;
            int SectorsPerLump = SectorsPerGranule * GranulesPerLump;
            int LumpCount = (TotalSectors + SectorsPerLump - 1) / SectorsPerLump;
            if ((LumpCount < 1) || (LumpCount > 0xCB))
                return false;

            int DirectoryLump = Boot[2];
            if (DirectoryLump >= LumpCount)
                return false;

            int DirectorySector = DirectoryLump * SectorsPerLump;
            if (DirectorySector + 2 >= TotalSectors)
                return false;

            var Gat = ReadLinear(Data, DirectorySector);
            if ((Gat == null) || (Gat[0xCB] != 0x82))
                return false;

            // The rest of the fixed GAT is filler.
            for (int I = LumpCount; I <= 0xCA; I++)
                if (Gat[I] != 0xFF)
                    return false;

            var Hit = ReadLinear(Data, DirectorySector + 1);
            if (Hit == null)
                return false;

            int DirectorySectors = 10 + Hit[0x1F];
            for (int I = 0; I < 256; I++)
            {
                if ((I != 0x1F) && (Hit[I] != 0))
                    DirectorySectors = Math.Max(DirectorySectors, (I & 0x1F) + 3);
            }
            if ((DirectorySectors < 3) || (DirectorySectors > 34) ||
                (DirectorySector + DirectorySectors > TotalSectors))
                return false;

            int GranulesPerDir = (DirectorySectors + SectorsPerGranule - 1) /
                SectorsPerGranule;
            if ((GranulesPerDir < 1) || (GranulesPerDir > 8))
                return false;
            int DirectoryMask = (1 << GranulesPerDir) - 1;
            if ((Gat[DirectoryLump] & DirectoryMask) != DirectoryMask)
                return false;

            var Entries = new Dictionary<int, byte[]>();
            int Primaries = 0;
            int Matches = 0;
            for (int Block = 0; Block < DirectorySectors - 2; Block++)
            {
                var DataSector = ReadLinear(Data, DirectorySector + 2 + Block);
                if (DataSector == null)
                    continue;

                for (int Index = 0; Index < 8; Index++)
                {
                    var Entry = new byte[32];
                    Array.Copy(DataSector, Index * 32, Entry, 0, 32);
                    int Dec = (Index << 5) | Block;
                    Entries[Dec] = Entry;
                    if (IsPrimaryEntry(Entry))
                    {
                        Primaries++;
                        if (Hit[Dec] == HashEntryName(Entry))
                            Matches++;
                    }
                }
            }

            if ((Primaries < 1) || (Matches != Primaries))
                return false;

            // DIR/SYS must own exactly the directory's granules.
            bool DirectoryOwned = false;
            foreach (var Pair in Entries)
            {
                if (!IsPrimaryEntry(Pair.Value))
                    continue;
                if ((DecodeField(Pair.Value, 5, 8) != "DIR") ||
                    (DecodeField(Pair.Value, 13, 3) != "SYS"))
                    continue;

                int Lump = Pair.Value[22];
                int Info = Pair.Value[23];
                if ((Lump == DirectoryLump) && (((Info >> 5) & 0x07) == 0) &&
                    (((Info & 0x1F) + 1) == GranulesPerDir))
                    DirectoryOwned = true;
            }
            if (!DirectoryOwned)
                return false;

            var Tracks = new Dictionary<int, byte[]>[CylinderCount];
            for (int Cylinder = 0; Cylinder < CylinderCount; Cylinder++)
            {
                var Track = new Dictionary<int, byte[]>();
                for (int Sector = 0; Sector < 32; Sector++)
                {
                    var DataSector = ReadLinear(Data, Cylinder * 32 + Sector);
                    if (DataSector != null)
                        Track[Sector] = DataSector;
                }
                Tracks[Cylinder] = Track;
            }

            Reader = new Newdos80Reader(new Parsed
            {
                Tracks = Tracks,
                PhysicalSides = 1,
                CylinderCount = CylinderCount,
                SectorsPerTrack = 32,
                SectorsPerCylinder = 32,
                SectorsPerGranule = SectorsPerGranule,
                GranulesPerLump = GranulesPerLump,
                DataStartSector = 0,
                DirectorySector = DirectorySector,
                DirectorySectors = DirectorySectors,
                Entries = Entries
            });
            return true;
        }

        private static bool TryParseHint(string SourceName, out int SectorsPerGranule,
            out int GranulesPerLump)
        {
            SectorsPerGranule = 0;
            GranulesPerLump = 0;
            if (String.IsNullOrEmpty(SourceName) ||
                !SourceName.StartsWith("newdos80:", StringComparison.OrdinalIgnoreCase))
                return false;

            foreach (var Part in SourceName.Split(':'))
            {
                int Value;
                if (Part.StartsWith("spg=", StringComparison.OrdinalIgnoreCase) &&
                    Int32.TryParse(Part.Substring(4), out Value))
                    SectorsPerGranule = Value;
                else if (Part.StartsWith("gpl=", StringComparison.OrdinalIgnoreCase) &&
                    Int32.TryParse(Part.Substring(4), out Value))
                    GranulesPerLump = Value;
            }
            return (SectorsPerGranule > 0) && (GranulesPerLump > 0);
        }

        private static byte[] ReadLinear(byte[] Data, int AbsoluteSector)
        {
            long Offset = (long)AbsoluteSector * SectorSize;
            if ((Offset < 0) || (Offset + SectorSize > Data.Length))
                return null;

            var Result = new byte[SectorSize];
            Array.Copy(Data, Offset, Result, 0, SectorSize);
            return Result;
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

        private FileEntry BuildFile(byte[] Entry, int Dec)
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
                Extents = ReadExtents(Entry, Dec)
            };
        }

        private byte[] ReadFile(FileEntry File)
        {
            var Result = new byte[File.Size];
            int Written = 0;

            foreach (var Extent in File.Extents)
            {
                int Start = Extent.Lump * GranulesPerLump + Extent.GranuleOffset;
                for (int Granule = 0; (Granule < Extent.GranuleCount) && (Written < Result.Length);
                     Granule++)
                {
                    int Sector = DataStartSector + (Start + Granule) * SectorsPerGranule;
                    for (int Offset = 0;
                         (Offset < SectorsPerGranule) && (Written < Result.Length);
                         Offset++)
                    {
                        var Data = ReadAbsoluteSector(Sector + Offset);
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

        private List<Extent> ReadExtents(byte[] Entry, int Dec)
        {
            var Result = new List<Extent>();
            var Visited = new HashSet<int>();
            var Current = Entry;
            int CurrentDec = Dec;

            while ((Current != null) && Visited.Add(CurrentDec))
            {
                for (int Index = 0; Index < 5; Index++)
                {
                    int Offset = 22 + Index * 2;
                    int Lump = Current[Offset];
                    int Info = Current[Offset + 1];
                    if ((Lump == 0xFF) || (Lump == 0xFE))
                        break;

                    Result.Add(new Extent(Lump, (Info >> 5) & 0x07,
                        (Info & 0x1F) + 1));
                }

                if (Current[30] != 0xFE)
                    break;

                int Next = Current[31];
                if ((Next == 0xFF) || !EntriesByDec.TryGetValue(Next, out Current))
                    break;
                CurrentDec = Next;
            }
            return Result;
        }

        private static uint ReadSize(byte[] Entry)
        {
            int Count = Entry[20] | (Entry[21] << 8);
            int Eof = Entry[3];
            int Size = Count * SectorSize + Eof;
            if (Eof > 0)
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
                if ((Entry[I] < 32) || (Entry[I] > 126))
                    return false;

            char First = (char)Entry[5];
            return (First != ' ') && (First != '\0');
        }

        private byte[] ReadAbsoluteSector(int Absolute)
        {
            if ((Absolute < 0) || (Absolute >= CylinderCount * SectorsPerCylinder))
                return null;

            int Cylinder = Absolute / SectorsPerCylinder;
            int Within = Absolute % SectorsPerCylinder;
            int Side = Within / SectorsPerTrack;
            int Sector = Within % SectorsPerTrack;
            int Track = Cylinder * PhysicalSides + Side;
            if ((Track < 0) || (Track >= Tracks.Length))
                return null;
            return Tracks[Track].TryGetValue(Sector, out var Data) ? Data : null;
        }

        private static bool TryParse(byte[] Data, out Parsed Image)
        {
            Image = null;

            if ((Data == null) || (Data.Length < HeaderSize + TrackHeaderSize))
                return false;
            int CylinderCount = Data[1];
            int PhysicalSides = (Data[4] & 0x10) != 0 ? 1 : 2;
            int TrackLength = Data[2] | (Data[3] << 8);
            int TrackCount = CylinderCount * PhysicalSides;
            if ((CylinderCount <= 0) || (CylinderCount > 100) || (TrackCount > 255) ||
                (TrackLength < TrackHeaderSize + SectorSize))
                return false;

            int PresentTracks = (int)Math.Min(TrackCount,
                (Data.Length - HeaderSize) / TrackLength);
            if (PresentTracks <= 0)
                return false;

            var Tracks = new Dictionary<int, byte[]>[TrackCount];
            for (int Track = 0; Track < TrackCount; Track++)
                Tracks[Track] = Track < PresentTracks
                    ? ReadTrack(Data, HeaderSize + Track * TrackLength, TrackLength)
                    : new Dictionary<int, byte[]>();

            // The PDRIVE table lives in cylinder 0 sector 2, or in cylinder 1
            // sector 2 when cylinder 0 is formatted in the other density.
            var Pdrive = ReadSector(Tracks, PhysicalSides, 0, 0, 2);
            bool DataStartsAtCylinder1 = false;
            if ((Pdrive == null) || IsErased(Pdrive))
            {
                Pdrive = ReadSector(Tracks, PhysicalSides, 1, 0, 2);
                DataStartsAtCylinder1 = true;
            }
            if (Pdrive == null)
                return false;

            int Ddsl = Pdrive[0];
            int LumpCountRecorded = Pdrive[1];
            int Tc = Pdrive[3];
            int Spt = Pdrive[4];
            int Gpl = Pdrive[5];
            int Ddsl2 = Pdrive[8];
            int Ddga = Pdrive[9];
            int Flags = Pdrive[14];
            if ((Ddsl != Ddsl2) || (Tc < 1) || (Tc > 96) || (Spt < 1) || (Spt > 72) ||
                (Gpl < 1) || (Gpl > 8) || (Ddga < 2) || (Ddga > 6))
                return false;
            if ((Spt % PhysicalSides) != 0)
                return false;
            if ((Spt < GranuleSectors * Gpl) || (Tc > CylinderCount))
                return false;

            int SectorsPerTrack = Spt / PhysicalSides;
            int LumpSectors = GranuleSectors * Gpl;
            int TotalSectors = Tc * Spt;
            if ((TotalSectors % LumpSectors) != 0)
                return false;
            int LumpCount = TotalSectors / LumpSectors;
            if ((LumpCountRecorded != 0) && (LumpCountRecorded != LumpCount))
                return false;

            bool DataStartsAt1 = DataStartsAtCylinder1 || ((Flags & 0x04) != 0);
            int DataStartSector = DataStartsAt1 ? Spt : 0;
            int DirectorySector = DataStartSector + Ddsl * LumpSectors;
            int DirectorySectors = Ddga * GranuleSectors;
            if ((DirectorySector < 0) ||
                (DirectorySector + DirectorySectors > DataStartSector + TotalSectors))
                return false;

            var Gat = ReadAbsolute(Tracks, PhysicalSides, SectorsPerCylinder: Spt,
                SectorsPerTrack, CylinderCount, DirectorySector);
            var Hit = ReadAbsolute(Tracks, PhysicalSides, Spt,
                SectorsPerTrack, CylinderCount, DirectorySector + 1);
            if ((Gat == null) || (Hit == null))
                return false;

            int Mask = (0xFF << Gpl) & 0xFF;
            for (int Lump = 0; Lump < LumpCount; Lump++)
                if ((Gat[Lump] & Mask) != Mask)
                    return false;

            var Entries = new Dictionary<int, byte[]>();
            int Primaries = 0;
            int Matches = 0;
            for (int Sector = 0; Sector < DirectorySectors - 2; Sector++)
            {
                var DataSector = ReadAbsolute(Tracks, PhysicalSides, Spt,
                    SectorsPerTrack, CylinderCount, DirectorySector + 2 + Sector);
                if (DataSector == null)
                    continue;

                for (int Index = 0; Index < 8; Index++)
                {
                    var Entry = new byte[32];
                    Array.Copy(DataSector, Index * 32, Entry, 0, 32);
                    int Dec = (Index << 5) | Sector;
                    Entries[Dec] = Entry;
                    if (IsPrimaryEntry(Entry))
                    {
                        Primaries++;
                        if (Hit[Dec] == HashEntryName(Entry))
                            Matches++;
                    }
                }
            }

            if ((Primaries > 0) && (Matches == 0))
                return false;

            Image = new Parsed
            {
                Tracks = Tracks,
                PhysicalSides = PhysicalSides,
                CylinderCount = CylinderCount,
                SectorsPerTrack = SectorsPerTrack,
                SectorsPerCylinder = Spt,
                SectorsPerGranule = GranuleSectors,
                GranulesPerLump = Gpl,
                DataStartSector = DataStartSector,
                DirectorySector = DirectorySector,
                DirectorySectors = DirectorySectors,
                Entries = Entries
            };
            return true;
        }

        private static Dictionary<int, byte[]> ReadTrack(byte[] Data, int TrackBase, int TrackLength)
        {
            var Result = new Dictionary<int, byte[]>();
            int TrackEnd = TrackBase + TrackLength;

            for (int Pointer = 0; Pointer < TrackHeaderSize / 2; Pointer++)
            {
                int IdamOffset = (Data[TrackBase + Pointer * 2] |
                    (Data[TrackBase + Pointer * 2 + 1] << 8)) & 0x3FFF;
                int Idam = TrackBase + IdamOffset;
                if ((IdamOffset == 0) || (Idam + 7 > TrackEnd) || (Data[Idam] != 0xFE))
                    continue;

                int Sector = Data[Idam + 3];
                int SizeCode = Data[Idam + 4];
                if ((Sector < 0) || (Sector >= 64) || (SizeCode > 3))
                    continue;

                int Size = 128 << SizeCode;
                int DataMark = -1;
                for (int Offset = Idam + 7; Offset < Math.Min(TrackEnd, Idam + 7 + 128); Offset++)
                {
                    int Value = Data[Offset];
                    if ((Value == 0xFA) || (Value == 0xF9) ||
                        (Value == 0xFB) || (Value == 0xF8))
                    {
                        DataMark = Offset;
                        break;
                    }
                }
                if ((DataMark < 0) || (DataMark + 1 + Size > TrackEnd) || (Size != SectorSize))
                    continue;

                var SectorData = new byte[Size];
                Array.Copy(Data, DataMark + 1, SectorData, 0, Size);
                if (!Result.ContainsKey(Sector))
                    Result[Sector] = SectorData;
            }
            return Result;
        }

        private static byte[] ReadSector(Dictionary<int, byte[]>[] Tracks,
            int PhysicalSides, int Cylinder, int Side, int Sector)
        {
            int Track = Cylinder * PhysicalSides + Side;
            if ((Track < 0) || (Track >= Tracks.Length))
                return null;
            return Tracks[Track].TryGetValue(Sector, out var Data) ? Data : null;
        }

        private static byte[] ReadAbsolute(Dictionary<int, byte[]>[] Tracks,
            int PhysicalSides, int SectorsPerCylinder, int SectorsPerTrack,
            int CylinderCount, int Absolute)
        {
            if ((Absolute < 0) || (Absolute >= CylinderCount * SectorsPerCylinder))
                return null;
            int Cylinder = Absolute / SectorsPerCylinder;
            int Within = Absolute % SectorsPerCylinder;
            int Side = Within / SectorsPerTrack;
            int Sector = Within % SectorsPerTrack;
            return ReadSector(Tracks, PhysicalSides, Cylinder, Side, Sector);
        }

        private static bool IsErased(byte[] Sector)
        {
            for (int I = 0; I < 5; I++)
                if (Sector[I] != 0xE5)
                    return false;
            return true;
        }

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
                if (String.Equals(Child.Path, Key, StringComparison.Ordinal))
                    return Child;
            return null;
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
    }
}
