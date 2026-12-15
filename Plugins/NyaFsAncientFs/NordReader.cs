using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only NORD filesystem (Elektronika BK-0010/0011).
    ///
    /// NORD uses the MicroDOS block format with its own catalog header and
    /// end-of-catalog records:
    ///
    ///   sector 0      boot sector + catalog header (NORD label at byte 4)
    ///   sector 0..9   catalog (10 sectors, 157 x 24-byte records from 0x140)
    ///   sector 10..19 catalog copy (present when cat_status has bit 1)
    ///   0x018         number of names (NORD 3.5 excludes deleted files)
    ///   0x01A         first free sector
    ///   0x01C         write-protect marker (0123456)
    ///   0x024         catalog copies: 0/1 = one at sector 0, 2 = one at sector 10,
    ///                 3 = two copies
    ///   0x100         word 0xA72E (0123456) - family signature
    ///   0x136         disk size in 512-byte blocks
    ///   0x138         first data block (default 020)
    ///
    /// Catalog record (24 bytes):
    ///   0   status: 0 normal, 1 protected, 2 bad, 4 read-only,
    ///       0200..0377 deleted; for a subdirectory record this is its number
    ///   1   parent subdirectory number (0 = root)
    ///   2   name[14] (a subdirectory name starts with byte 0x7F)
    ///   16  first block
    ///   18  length in 512-byte blocks
    ///   20  BK load address
    ///   22  length in bytes modulo 65536
    ///
    /// The end of the catalog is marked by one of:
    ///   status 0 + empty name (the free-area record),
    ///   status 0377, dir 0377, name "-?..." (NORD 2.x),
    ///   status 0377 and len/address/length all 0177777 (NORD 3.5).
    /// </summary>
    public sealed class NordReader : IFilesystemReader, IReadCompleteness
    {
        private const int BlockSize = 512;
        private const int SignatureOffset = 0x100;    // octal 0400
        private const int CatStatusOffset = 0x24;     // octal 044
        private const int CatalogOffset = 0x140;      // octal 0500
        private const int CatalogEnd = 0x1000;        // octal 012000
        private const int CatalogSectors = 10;
        private const int CatalogBytes = CatalogSectors * BlockSize;
        private const int EntrySize = 24;             // octal 0030
        private const int MaxEntries = (CatalogEnd - CatalogOffset) / EntrySize;
        private const ushort Signature = 0xA72E;      // octal 0123456

        private const int NameOffset = 2;
        private const int NameLength = 14;
        private const int StartBlockOffset = 16;
        private const int LengthBlocksOffset = 18;
        private const int LengthBytesOffset = 22;

        private const byte DeletedFlag = 0x80;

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

        private sealed class RawFile
        {
            public string Name;
            public int Parent;
            public int StartBlock;
            public int Blocks;
            public int LengthBytes;
            public bool LogicalDisk;
            public uint Mode;
        }

        private readonly byte[] Data;
        private readonly int CatalogStart;
        private readonly int VolumeBlocks;

        private readonly Dictionary<int, Subdir> Subdirs = new Dictionary<int, Subdir>();
        private readonly Dictionary<string, List<FileEntry>> FilesByDir =
            new Dictionary<string, List<FileEntry>>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> ChildDirs =
            new Dictionary<string, List<string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, FileEntry> Files =
            new Dictionary<string, FileEntry>(StringComparer.Ordinal);

        public bool IsComplete { get; private set; } = true;
        public long VolumeBytes => Data.Length;

        public NordReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsNord(Data))
                throw new InvalidOperationException("Not a NORD filesystem");

            VolumeBlocks = Data.Length / BlockSize;
            int CatStatus = ReadU16(Data, CatStatusOffset);
            CatalogStart = (CatStatus == 2) ? CatalogSectors * BlockSize : 0;

            ReadDirectory();
        }

        public static bool IsNord(byte[] Data)
        {
            if ((Data == null) || (Data.Length < CatalogBytes) ||
                ((Data.Length % BlockSize) != 0))
                return false;
            if (ReadU16(Data, SignatureOffset) != Signature)
                return false;

            bool Labeled = Matches(Data, 4, "NORD ") || Matches(Data, 0xA0, "BY VOLAND");
            if (!Labeled)
                return false;

            int CatStatus = ReadU16(Data, CatStatusOffset);
            int CatStart = (CatStatus == 2) ? CatalogSectors * BlockSize : 0;
            if (CatStart + CatalogBytes > Data.Length)
                return false;

            int Blocks = Data.Length / BlockSize;
            bool Any = false;

            for (var I = 0; I < MaxEntries; I++)
            {
                int Off = CatStart + CatalogOffset + I * EntrySize;
                if (Off + EntrySize > Data.Length)
                    return false;

                if (IsEndOfCat(Data, Off))
                    return Any || (I == 0);

                if (!HasPlausibleName(Data, Off))
                    return false;

                byte Status = Data[Off];
                if ((Status & DeletedFlag) != 0)
                {
                    Any = true;
                    continue;
                }

                bool IsDir = Data[Off + NameOffset] == BkText.DirectoryPrefix;
                int Start = ReadU16(Data, Off + StartBlockOffset);
                int Length = ReadU16(Data, Off + LengthBlocksOffset);

                if (IsDir)
                {
                    if ((Status == 0) || (Status > 127))
                        return false;
                }
                else if ((Start > Blocks) || ((long)Start + Length > Blocks))
                    return false;

                Any = true;
            }

            return Any;
        }

        private static bool Matches(byte[] Data, int Offset, string Text)
        {
            if (Offset + Text.Length > Data.Length)
                return false;
            for (var I = 0; I < Text.Length; I++)
                if (Data[Offset + I] != (byte)Text[I])
                    return false;
            return true;
        }

        private static bool IsEndOfCat(byte[] Data, int Offset)
        {
            byte Status = Data[Offset];
            byte Dir = Data[Offset + 1];
            byte Name0 = Data[Offset + NameOffset];
            byte Name1 = Data[Offset + NameOffset + 1];

            if ((Status == 0) && (Name0 == 0))
                return true;

            if ((Status == 0xFF) && (Dir == 0xFF) &&
                (Name0 == (byte)'-') && (Name1 == (byte)'?'))
                return true;

            if ((Status == 0xFF) &&
                (ReadU16(Data, Offset + LengthBlocksOffset) == 0xFFFF) &&
                (ReadU16(Data, Offset + 20) == 0xFFFF) &&
                (ReadU16(Data, Offset + LengthBytesOffset) == 0xFFFF))
                return true;

            return false;
        }

        private void ReadDirectory()
        {
            var Markers = new List<Subdir>();
            var RawFiles = new List<RawFile>();

            for (var I = 0; I < MaxEntries; I++)
            {
                int Off = CatalogStart + CatalogOffset + I * EntrySize;
                if (Off + EntrySize > Data.Length)
                {
                    IsComplete = false;
                    break;
                }

                if (IsEndOfCat(Data, Off))
                    break;

                byte Status = Data[Off];
                byte Parent = Data[Off + 1];

                if ((Status & DeletedFlag) != 0)
                    continue;

                bool IsDir = Data[Off + NameOffset] == BkText.DirectoryPrefix;
                int NameStart = Off + NameOffset + (IsDir ? 1 : 0);
                int NameBytes = NameLength - (IsDir ? 1 : 0);
                var Name = BkText.DecodeName(Data, NameStart, NameBytes);
                if (string.IsNullOrEmpty(Name))
                {
                    IsComplete = false;
                    continue;
                }

                int Start = ReadU16(Data, Off + StartBlockOffset);
                int Blocks = ReadU16(Data, Off + LengthBlocksOffset);
                int LengthBytes = ReadU16(Data, Off + LengthBytesOffset);

                if (IsDir)
                {
                    if (Status == 0)
                    {
                        IsComplete = false;
                        continue;
                    }

                    Markers.Add(new Subdir
                    {
                        Number = Status,
                        Name = Name,
                        Parent = Parent
                    });
                    continue;
                }

                uint Mode = 0x1A4u; // 0644
                if ((Status & 0x49) != 0) // protected bits (octal 0111)
                    Mode = 0x124u;        // 0444
                if ((Status & 4) != 0)    // NORD 3.5 read-only
                    Mode = 0x124u;
                if ((Status & 2) != 0)    // bad
                    Mode = 0;

                bool LogicalDisk = (NameBytes > 1) && (Data[NameStart + 1] == (byte)':');

                RawFiles.Add(new RawFile
                {
                    Name = Name,
                    Parent = Parent,
                    StartBlock = Start,
                    Blocks = Blocks,
                    LengthBytes = LengthBytes,
                    LogicalDisk = LogicalDisk,
                    Mode = Mode
                });
            }

            foreach (var Marker in Markers)
            {
                if (!Subdirs.ContainsKey(Marker.Number))
                    Subdirs[Marker.Number] = Marker;
                else
                    IsComplete = false;
            }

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

                var Content = ReadFile(Raw.StartBlock, Raw.Blocks, Raw.LengthBytes, Raw.LogicalDisk);
                AddFile(Dir, new FileEntry
                {
                    Name = Raw.Name,
                    Content = Content,
                    Mode = Raw.Mode
                });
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
                return; // NORD keeps file versions; the first one wins here.

            Files[Path] = File;
            if (!FilesByDir.TryGetValue(Dir, out var List))
            {
                List = new List<FileEntry>();
                FilesByDir[Dir] = List;
            }
            List.Add(File);
        }

        private byte[] ReadFile(int StartBlock, int Blocks, int LengthBytes, bool LogicalDisk)
        {
            long FullSize = (long)Blocks * BlockSize;
            long Computed = (FullSize & 0xFFFF0000L) + LengthBytes;
            long Size;

            if (Blocks == 0)
            {
                if (LengthBytes != 0)
                    IsComplete = false;
                Size = 0;
            }
            else if (LogicalDisk)
                Size = FullSize;
            else if ((Computed <= 0) || (Computed > FullSize) || ((FullSize - Computed) >= BlockSize))
                Size = FullSize;
            else
                Size = Computed;

            if (Size == 0)
                return Array.Empty<byte>();

            long Offset = (long)StartBlock * BlockSize;
            if ((StartBlock < 0) || (Blocks < 0) ||
                ((long)StartBlock + Blocks > VolumeBlocks) ||
                (Offset < 0) || (Offset + Size > Data.Length))
            {
                IsComplete = false;
                if ((Offset < 0) || (Offset >= Data.Length))
                    return Array.Empty<byte>();

                long Available = Data.Length - Offset;
                int Copy = (int)Math.Min(Size, Available);
                var Partial = new byte[Copy];
                Buffer.BlockCopy(Data, (int)Offset, Partial, 0, Copy);
                return Partial;
            }

            var Result = new byte[Size];
            Buffer.BlockCopy(Data, (int)Offset, Result, 0, (int)Size);
            return Result;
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
                {
                    var FilePath = (P.Length == 0) ? File.Name : (P + "/" + File.Name);
                    Result.Add(new FilesystemEntry(FilesystemItemType.File, FilePath,
                        0, 0, File.Mode, (uint)File.Content.Length));
                }

            if (ChildDirs.TryGetValue(P, out var DirsHere))
                foreach (var DirPath in DirsHere)
                    Result.Add(new FilesystemEntry(FilesystemItemType.Directory,
                        DirPath, 0, 0, 0x1EDu, 0));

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

        private static bool HasPlausibleName(byte[] Data, int Offset)
        {
            bool IsDir = Data[Offset + NameOffset] == BkText.DirectoryPrefix;
            int NameStart = Offset + NameOffset + (IsDir ? 1 : 0);
            int NameBytes = NameLength - (IsDir ? 1 : 0);
            return !string.IsNullOrEmpty(BkText.DecodeName(Data, NameStart, NameBytes));
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));
    }
}
