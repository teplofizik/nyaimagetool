using System;
using System.Collections.Generic;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only TR-DOS filesystem (ZX Spectrum .trd images).
    ///
    /// The image is a raw disk: 256-byte sectors, 16 sectors per track.
    /// Sector 0..7 hold the 128-entry catalogue (16 bytes each); sector 8 is
    /// the disk-information sector; file data starts at track 1.
    ///
    /// Entry:
    ///   0   name[8] (space padded; first byte 0x01 = deleted, 0x00 = end)
    ///   8   extension (B/C/D/#/...)
    ///   9   first parameter (start address, program length, ...)
    ///   11  second parameter (length, array length, ...)
    ///   13  length in sectors
    ///   14  start sector
    ///   15  start track
    /// </summary>
    public sealed class TrDosReader : IFilesystemReader, IReadCompleteness
    {
        private const int SectorSize = 256;
        private const int SectorsPerTrack = 16;
        private const int CatalogueSize = 2048;
        private const int EntrySize = 16;
        private const int MaxEntries = 128;
        private const int DiskInfoOffset = 0x800;
        private const int DiskTypeOffset = DiskInfoOffset + 227;
        private const int FileCountOffset = DiskInfoOffset + 228;

        private sealed class TrDosFile
        {
            public string Name;
            public byte[] Content;
            public int StartTrack;
            public int StartSector;
            public int Sectors;
        }

        private readonly byte[] Data;
        private readonly List<TrDosFile> Files = new List<TrDosFile>();
        private readonly Dictionary<string, TrDosFile> ByName =
            new Dictionary<string, TrDosFile>(StringComparer.Ordinal);

        public bool IsComplete { get; private set; } = true;
        public long VolumeBytes => Data.Length;

        public TrDosReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsTrDos(Data))
                throw new InvalidOperationException("Not a TR-DOS image");

            ParseCatalogue();
        }

        public static bool IsTrDos(byte[] Data)
        {
            if ((Data == null) || (Data.Length < DiskInfoOffset + SectorSize))
                return false;
            if ((Data.Length % SectorSize) != 0)
                return false;

            int DiskType = Data[DiskTypeOffset];
            if ((DiskType < 22) || (DiskType > 25))
                return false;

            // The system sector is reserved up to the disk-information fields.
            if (Data[DiskInfoOffset] != 0)
                return false;

            int Blocks = Data.Length / SectorSize;
            int Files = 0;
            var SawEnd = false;

            for (var I = 0; I < MaxEntries; I++)
            {
                int Off = I * EntrySize;
                if (Off + EntrySize > Data.Length)
                    return false;

                byte First = Data[Off];
                if (First == 0)
                {
                    SawEnd = true;
                    break;
                }
                if (First == 1)
                    continue;

                var Name = ReadName(Data, Off);
                if ((Name == null) || (Name.Length == 0))
                    return false;

                int Sectors = Data[Off + 13];
                int StartSector = Data[Off + 14];
                int StartTrack = Data[Off + 15];
                long Start = ((long)StartTrack * SectorsPerTrack + StartSector) * SectorSize;
                if ((Start + (long)Sectors * SectorSize) > Data.Length)
                    return false;

                Files++;
            }

            if (!SawEnd && (Files == 0))
                return false;

            int DeclaredFiles = Data[FileCountOffset];
            if ((DeclaredFiles != 0) && (DeclaredFiles != Files))
                return false;

            return (Files > 0) || SawEnd;
        }

        private void ParseCatalogue()
        {
            int Blocks = Data.Length / SectorSize;

            for (var I = 0; I < MaxEntries; I++)
            {
                int Off = I * EntrySize;
                byte First = Data[Off];
                if (First == 0)
                    break;
                if (First == 1)
                    continue;

                var Name = ReadName(Data, Off);
                if (Name == null)
                {
                    IsComplete = false;
                    continue;
                }

                int P1 = Data[Off + 9] | (Data[Off + 10] << 8);
                int P2 = Data[Off + 11] | (Data[Off + 12] << 8);
                int Sectors = Data[Off + 13];
                int StartSector = Data[Off + 14];
                int StartTrack = Data[Off + 15];
                int Ext = Data[Off + 8];

                long Start = ((long)StartTrack * SectorsPerTrack + StartSector) * SectorSize;
                long Allocated = (long)Sectors * SectorSize;
                if ((Start + Allocated) > Data.Length)
                {
                    IsComplete = false;
                    continue;
                }

                int Length = ResolveLength((char)Ext, P1, P2, Sectors);
                if ((Length < 0) || (Length > Allocated))
                    Length = (int)Allocated;

                var Content = new byte[Length];
                if (Length > 0)
                    Buffer.BlockCopy(Data, (int)Start, Content, 0, Length);

                var File = new TrDosFile
                {
                    Name = Name,
                    Content = Content,
                    StartTrack = StartTrack,
                    StartSector = StartSector,
                    Sectors = Sectors
                };

                if (!ByName.ContainsKey(Name))
                {
                    Files.Add(File);
                    ByName[Name] = File;
                }
            }
        }

        private static int ResolveLength(char Ext, int P1, int P2, int Sectors)
        {
            int Allocated = Sectors * SectorSize;
            int Declared;
            bool Strict;

            switch (Ext)
            {
                case 'B':
                    Declared = P1;
                    Strict = true;
                    break;
                case 'D':
                    Declared = P2;
                    Strict = false;
                    break;
                case '#':
                    Declared = Math.Max(P2, 4096);
                    Strict = false;
                    break;
                default:
                    Declared = P2;
                    Strict = (Ext == 'C');
                    break;
            }

            if (Strict)
            {
                int Need = (Declared + SectorSize - 1) / SectorSize;
                return (Need == Sectors) ? Math.Min(Declared, Allocated) : Allocated;
            }

            return (Declared > 0) ? Math.Min(Declared, Allocated) : Allocated;
        }

        private static string ReadName(byte[] Data, int Offset)
        {
            var Name = new char[8];
            for (var I = 0; I < Name.Length; I++)
                Name[I] = ' ';
            var HasChar = false;
            for (var I = 0; I < 8; I++)
            {
                byte B = Data[Offset + I];
                if (B == 0)
                    break;
                if ((B < 0x20) || (B > 0x7E))
                    return null;
                Name[I] = (char)B;
                HasChar = true;
            }

            if (!HasChar)
                return null;

            var Base = new string(Name).TrimEnd(' ');
            byte ExtByte = Data[Offset + 8];
            if ((ExtByte >= 0x20) && (ExtByte <= 0x7E) && (ExtByte != (byte)' '))
                return Base + "." + (char)ExtByte;
            return Base;
        }

        public byte[] Read(string Path)
        {
            var P = Normalize(Path);
            return ByName.TryGetValue(P, out var File) ? File.Content : null;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (Normalize(Path).Length != 0)
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            foreach (var File in Files)
                Result.Add(new FilesystemEntry(FilesystemItemType.File, File.Name,
                    0, 0, 0x1A4, (uint)File.Content.Length));
            return Result.ToArray();
        }

        public static string Normalize(string Path)
        {
            if (string.IsNullOrEmpty(Path)) return "";
            Path = Path.Replace('\\', '/');
            while (Path.StartsWith("./")) Path = Path.Substring(2);
            while (Path.Contains("//")) Path = Path.Replace("//", "/");
            if (Path.StartsWith("/")) Path = Path.Substring(1);
            return Path.TrimEnd('/');
        }
    }
}
