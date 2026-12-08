using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only ANDOS filesystem (Elektronika BK-0010/0011).
    ///
    /// ANDOS uses a FAT12 volume with a BK-specific root directory:
    ///   block 0      PDP-11 boot code + MS-DOS BPB ("ANDOS" OEM name)
    ///   blocks 1-2   FAT copy 1
    ///   blocks 3-4   FAT copy 2
    ///   blocks 5-11  root directory, 112 entries x 32 bytes
    ///   block 12+    data; cluster N (N >= 2) starts at block (N+1)*4
    ///
    /// Directory entry (32 bytes):
    ///   0   name[8]
    ///   8   extension[3]
    ///   11  attribute (0x10 = subdirectory, 0x08 = volume label, 0x01 = read-only)
    ///   12  reserved[8]
    ///   20  subdirectory number
    ///   21  parent subdirectory number (0 = root)
    ///   22  BK load address
    ///   24  MS-DOS date
    ///   26  first cluster
    ///   28  length (u32)
    ///
    /// ANDOS 3.x keeps a single flat directory: subdirectories are marker
    /// entries with a zero first cluster and a number in byte 20; files point
    /// to their parent number in byte 21.
    /// </summary>
    public sealed class AndosReader : IFilesystemReader, IReadCompleteness
    {
        private const int EntrySize = 32;
        private const byte Deleted = 0xE5;
        private const byte AttrReadOnly = 0x01;
        private const byte AttrVolume = 0x08;
        private const byte AttrDirectory = 0x10;
        private const int FatEnd = 0xFF8;

        private sealed class Subdir
        {
            public int Number;
            public string Name;
            public int Parent;
            public string Path;
        }

        private sealed class FileEntry
        {
            public string Name;
            public byte[] Content;
            public uint Mode;
        }

        private readonly byte[] Data;
        private readonly byte[] Fat;
        private readonly int RootOffset;
        private readonly int DataOffset;
        private readonly int ClusterSize;
        private readonly int TotalClusters;
        private readonly int RootEntries;

        private readonly Dictionary<int, Subdir> Subdirs = new Dictionary<int, Subdir>();
        private readonly Dictionary<string, Subdir> SubdirsByPath =
            new Dictionary<string, Subdir>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<FileEntry>> FilesByDir =
            new Dictionary<string, List<FileEntry>>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> ChildDirs =
            new Dictionary<string, List<string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, FileEntry> Files =
            new Dictionary<string, FileEntry>(StringComparer.Ordinal);

        public bool IsComplete { get; private set; } = true;
        public long VolumeBytes => Data.Length;

        public AndosReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsAndos(Data))
                throw new InvalidOperationException("Not an ANDOS filesystem");

            int BytesPerSector = ReadU16(Data, 11);
            int SectorsPerCluster = Data[13];
            int Reserved = ReadU16(Data, 14);
            int FatCount = Data[16];
            RootEntries = ReadU16(Data, 17);
            int TotalSectors = ReadU16(Data, 19);
            int SectorsPerFat = ReadU16(Data, 22);

            RootOffset = (Reserved + FatCount * SectorsPerFat) * BytesPerSector;
            DataOffset = RootOffset + RootEntries * EntrySize;
            ClusterSize = SectorsPerCluster * BytesPerSector;
            TotalClusters = ((TotalSectors * BytesPerSector - DataOffset) / ClusterSize) + 2;

            int FatOffset = Reserved * BytesPerSector;
            int FatSize = SectorsPerFat * BytesPerSector;
            Fat = new byte[Math.Min(FatSize, Math.Max(0, Data.Length - FatOffset))];
            if (Fat.Length > 0)
                Buffer.BlockCopy(Data, FatOffset, Fat, 0, Fat.Length);

            ReadDirectory();
        }

        public static bool IsAndos(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 512) || ((Data.Length % 512) != 0))
                return false;
            if ((Data[4] != (byte)'A') || (Data[5] != (byte)'N') || (Data[6] != (byte)'D') ||
                (Data[7] != (byte)'O') || (Data[8] != (byte)'S'))
                return false;

            int BytesPerSector = ReadU16(Data, 11);
            int SectorsPerCluster = Data[13];
            int Reserved = ReadU16(Data, 14);
            int FatCount = Data[16];
            int RootEntries = ReadU16(Data, 17);
            int TotalSectors = ReadU16(Data, 19);
            int Media = Data[21];
            int SectorsPerFat = ReadU16(Data, 22);

            if ((BytesPerSector != 512) || (SectorsPerCluster < 1) || (SectorsPerCluster > 64) ||
                (Reserved < 1) || (FatCount < 1) || (FatCount > 4) ||
                (RootEntries < 1) || (RootEntries > 512) || (TotalSectors < 8) ||
                (Media != 0xF9) || (SectorsPerFat < 1))
                return false;

            long Root = (long)(Reserved + FatCount * SectorsPerFat) * BytesPerSector;
            long DirEnd = Root + (long)RootEntries * EntrySize;
            if ((DirEnd > Data.Length) || ((long)TotalSectors * BytesPerSector > Data.Length))
                return false;

            // At least one plausible entry (or an empty directory marker).
            for (var I = 0; I < RootEntries; I++)
            {
                int Off = (int)Root + I * EntrySize;
                byte First = Data[Off];
                if (First == 0)
                    return I == 0;
                if (First == Deleted)
                    continue;

                var Name = ReadName(Data, Off);
                if ((Name == null) || (Name.Length == 0))
                    return false;

                byte Attr = Data[Off + 11];
                int FirstCluster = ReadU16(Data, Off + 26);
                if (((Attr & AttrDirectory) != 0) && (FirstCluster != 0))
                    return false; // ANDOS uses flat marker entries, not FAT subdirs
                if (((Attr & AttrVolume) != 0) && (Name.Length == 0))
                    return false;
                return true;
            }

            return false;
        }

        private void ReadDirectory()
        {
            var Markers = new List<Subdir>();
            var RawFiles = new List<(string Name, int Parent, int First, uint Length, uint Mode)>();

            for (var I = 0; I < RootEntries; I++)
            {
                int Off = RootOffset + I * EntrySize;
                if (Off + EntrySize > Data.Length)
                {
                    IsComplete = false;
                    break;
                }

                byte First = Data[Off];
                if (First == 0)
                    break;
                if (First == Deleted)
                    continue;

                var Name = ReadName(Data, Off);
                if (Name == null)
                {
                    IsComplete = false;
                    continue;
                }

                byte Attr = Data[Off + 11];
                if ((Attr & AttrVolume) != 0)
                    continue;

                int SubdirNumber = Data[Off + 20];
                int Parent = Data[Off + 21];
                int FirstCluster = ReadU16(Data, Off + 26);
                uint Length = ReadU32(Data, Off + 28);

                if ((Attr & AttrDirectory) != 0)
                {
                    if (FirstCluster != 0)
                    {
                        // Standard FAT subdirectory: not produced by ANDOS itself.
                        IsComplete = false;
                        continue;
                    }

                    if (SubdirNumber != 0)
                        Markers.Add(new Subdir
                        {
                            Number = SubdirNumber,
                            Name = Name,
                            Parent = Parent
                        });
                    continue;
                }

                uint Mode = ((Attr & AttrReadOnly) != 0) ? 0x124u : 0x1A4u;
                RawFiles.Add((Name, Parent, FirstCluster, Length, Mode));
            }

            foreach (var Marker in Markers)
                if (!Subdirs.ContainsKey(Marker.Number))
                    Subdirs[Marker.Number] = Marker;

            var Resolving = new HashSet<int>();
            foreach (var Marker in Markers)
                ResolveSubdir(Marker.Number, Resolving);

            foreach (var Raw in RawFiles)
            {
                var Dir = "";
                if (Raw.Parent != 0)
                {
                    if (Subdirs.TryGetValue(Raw.Parent, out var Parent))
                        Dir = Parent.Path;
                    else
                        IsComplete = false;
                }

                var Content = ReadFile(Raw.First, Raw.Length);
                var File = new FileEntry { Name = Raw.Name, Content = Content, Mode = Raw.Mode };
                AddFile(Dir, File);
            }
        }

        private string ResolveSubdir(int Number, HashSet<int> Resolving)
        {
            if (!Subdirs.TryGetValue(Number, out var Subdir))
                return "";
            if (!string.IsNullOrEmpty(Subdir.Path))
                return Subdir.Path;
            if (!Resolving.Add(Number))
            {
                IsComplete = false;
                return "";
            }

            var ParentPath = "";
            if (Subdir.Parent != 0)
            {
                if (Subdirs.ContainsKey(Subdir.Parent))
                    ParentPath = ResolveSubdir(Subdir.Parent, Resolving);
                else
                    IsComplete = false;
            }

            Subdir.Path = (ParentPath.Length == 0) ? Subdir.Name : (ParentPath + "/" + Subdir.Name);
            SubdirsByPath[Subdir.Path] = Subdir;
            Resolving.Remove(Number);

            if (!ChildDirs.TryGetValue(ParentPath, out var Children))
            {
                Children = new List<string>();
                ChildDirs[ParentPath] = Children;
            }
            if (!Children.Contains(Subdir.Path))
                Children.Add(Subdir.Path);

            return Subdir.Path;
        }

        private void AddFile(string Dir, FileEntry File)
        {
            var Path = (Dir.Length == 0) ? File.Name : (Dir + "/" + File.Name);
            if (Files.ContainsKey(Path))
            {
                IsComplete = false;
                return;
            }

            Files[Path] = File;
            if (!FilesByDir.TryGetValue(Dir, out var List))
            {
                List = new List<FileEntry>();
                FilesByDir[Dir] = List;
            }
            List.Add(File);
        }

        private byte[] ReadFile(int FirstCluster, uint Length)
        {
            if (Length == 0)
                return Array.Empty<byte>();
            if (Length > Int32.MaxValue)
            {
                IsComplete = false;
                return Array.Empty<byte>();
            }

            var Result = new byte[Length];
            var Seen = new HashSet<int>();
            int Cluster = FirstCluster;
            int Position = 0;

            while (Position < Result.Length)
            {
                if ((Cluster < 2) || (Cluster >= TotalClusters) || !Seen.Add(Cluster))
                {
                    IsComplete = false;
                    break;
                }

                long Offset = (long)DataOffset + (long)(Cluster - 2) * ClusterSize;
                if ((Offset < 0) || (Offset + ClusterSize > Data.Length))
                {
                    IsComplete = false;
                    break;
                }

                int Copy = Math.Min(ClusterSize, Result.Length - Position);
                Buffer.BlockCopy(Data, (int)Offset, Result, Position, Copy);
                Position += Copy;

                int Next = FatNext(Cluster);
                if ((Next < 2) || (Next >= FatEnd))
                    break;
                Cluster = Next;
            }

            if (Position < Result.Length)
                IsComplete = false;

            return Result;
        }

        private int FatNext(int Cluster)
        {
            int Offset = Cluster * 3 / 2;
            if ((Offset < 0) || (Offset + 1 >= Fat.Length))
                return FatEnd;

            int Value = Fat[Offset] | (Fat[Offset + 1] << 8);
            return ((Cluster & 1) != 0) ? (Value >> 4) : (Value & 0xFFF);
        }

        public byte[] Read(string Path)
        {
            var P = Normalize(Path);
            return Files.TryGetValue(P, out var File) ? File.Content : null;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var P = Normalize(Path);
            var Result = new List<FilesystemEntry>();

            if (FilesByDir.TryGetValue(P, out var FilesHere))
                foreach (var File in FilesHere)
                    Result.Add(new FilesystemEntry(FilesystemItemType.File, Combine(P, File.Name),
                        0, 0, File.Mode, (uint)File.Content.Length));

            if (ChildDirs.TryGetValue(P, out var DirsHere))
                foreach (var DirPath in DirsHere)
                    Result.Add(new FilesystemEntry(FilesystemItemType.Directory,
                        DirPath, 0, 0, 0x1EDu, 0));

            return Result.ToArray();
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;

        public static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path)) return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./")) Path = Path.Substring(2);
            while (Path.Contains("//")) Path = Path.Replace("//", "/");
            if (Path.StartsWith("/")) Path = Path.Substring(1);
            return Path.TrimEnd('/');
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var Name = new char[8];
            var Ext = new char[3];
            for (var I = 0; I < Name.Length; I++)
                Name[I] = ' ';
            for (var I = 0; I < Ext.Length; I++)
                Ext[I] = ' ';

            var HasChar = false;
            for (var I = 0; I < Name.Length; I++)
            {
                byte B = Data[Offset + I];
                if (B == 0)
                    break;
                if ((B < 0x20) || (B > 0x7E))
                    return null;
                Name[I] = (char)B;
                HasChar = true;
            }

            for (var I = 0; I < Ext.Length; I++)
            {
                byte B = Data[Offset + 8 + I];
                if (B == 0)
                    break;
                if ((B < 0x20) || (B > 0x7E))
                    return null;
                Ext[I] = (char)B;
            }

            if (!HasChar)
                return null;

            var Base = new string(Name).TrimEnd(' ');
            var Extension = new string(Ext).TrimEnd(' ');
            return (Extension.Length > 0) ? (Base + "." + Extension) : Base;
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) |
                   (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
    }
}
