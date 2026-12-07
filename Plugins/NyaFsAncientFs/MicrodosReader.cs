using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only MicroDOS block filesystem (Elektronika BK-0010/0011).
    ///
    /// MicroDOS keeps its catalog in the first blocks of the disk. The layout
    /// is shared by the whole "MicroDOS format" family (MicroDOS, NORTON,
    /// MKDOS, AO-DOS), so the same reader also opens MKDOS/NORTON disks:
    ///
    ///   block 0      boot sector and the catalog header
    ///   0x030        number of catalog records (0xFFFF = full catalog)
    ///   0x032        used blocks (MKDOS) / first free sector (NORD)
    ///   0x100        word 0xA72E (octal 0123456) - catalog signature
    ///   0x136        disk size in 512-byte blocks (octal 0466)
    ///   0x140        catalog: 24-byte records (octal 0500)
    ///
    /// Catalog record (24 bytes):
    ///   0   status: 0 normal, 1 protected, 2 bad, 0200..0377 deleted;
    ///       for a subdirectory record this is the subdirectory number
    ///   1   parent subdirectory number (0 = root)
    ///   2   name[14] (a subdirectory name starts with byte 0x7F)
    ///   16  first block
    ///   18  length in 512-byte blocks
    ///   20  BK load address
    ///   22  length in bytes modulo 65536
    ///
    /// Files are contiguous. A file's exact size is
    /// <c>((blocks * 512) &amp; 0xFFFF0000) + length</c>; the 16-bit length field
    /// is the low word of the size. Subdirectories are flat records with their
    /// own number; files point to the parent number in byte 1.
    /// </summary>
    public sealed class MicrodosReader : IFilesystemReader, IReadCompleteness
    {
        private const int BlockSize = 512;
        private const int SignatureOffset = 0x100;   // octal 0400
        private const int DiskSizeOffset = 0x136;    // octal 0466
        private const int RecordCountOffset = 0x18;  // octal 0030
        private const int CatalogOffset = 0x140;     // octal 0500
        private const int CatalogEnd = 0x1000;       // octal 012000
        private const int EntrySize = 24;            // octal 0030
        private const int MaxEntries = (CatalogEnd - CatalogOffset) / EntrySize;
        private const ushort Signature = 0xA72E;     // octal 0123456

        private const int NameOffset = 2;
        private const int NameLength = 14;
        private const int StartBlockOffset = 16;
        private const int LengthBlocksOffset = 18;
        private const int LengthBytesOffset = 22;

        private const byte DeletedFlag = 0x80;
        private const byte DirectoryPrefix = 0x7F;

        private const string Koi8RHigh =
            "─│┌┐└┘├┤┬┴┼▀▄█▌▐░▒▓⌠■∙√≈≤≥\u00A0⌡°²·÷═║╒ё╓╔╕╖╗╘╙╚╛╜╝╞╟╠╡Ё╢╣╤╥╦╧╨╩╪╫╬©" +
            "юабцдефгхийклмнопярстужвьызшэщчъЮАБЦДЕФГХИЙКЛМНОПЯРСТУЖВЬЫЗШЭЩЧЪ";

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
            public uint Mode;
        }

        private readonly byte[] Data;
        private readonly int DiskBlocks;

        private readonly Dictionary<int, Subdir> Subdirs = new Dictionary<int, Subdir>();
        private readonly Dictionary<string, List<FileEntry>> FilesByDir =
            new Dictionary<string, List<FileEntry>>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> ChildDirs =
            new Dictionary<string, List<string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, FileEntry> Files =
            new Dictionary<string, FileEntry>(StringComparer.Ordinal);

        public bool IsComplete { get; private set; } = true;
        public long VolumeBytes => Data.Length;

        public MicrodosReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsMicrodos(Data))
                throw new InvalidOperationException("Not a MicroDOS filesystem");

            int DeclaredBlocks = ReadU16(Data, DiskSizeOffset);
            if ((DeclaredBlocks <= 0) || ((long)DeclaredBlocks * BlockSize > Data.Length))
            {
                IsComplete = false;
                DiskBlocks = Data.Length / BlockSize;
            }
            else
                DiskBlocks = DeclaredBlocks;

            ReadDirectory();
        }

        public static bool IsMicrodos(byte[] Data)
        {
            if ((Data == null) || (Data.Length < (CatalogOffset + EntrySize)) ||
                ((Data.Length % BlockSize) != 0))
                return false;
            if (ReadU16(Data, SignatureOffset) != Signature)
                return false;

            int Blocks = ReadU16(Data, DiskSizeOffset);
            if ((Blocks <= 0) || ((long)Blocks * BlockSize > Data.Length))
                return false;

            // Leave NORD and the AO-DOS extended format to their own readers.
            if (IsNord(Data) || IsAoDos(Data))
                return false;

            int Count = ReadU16(Data, RecordCountOffset);
            if ((Count > MaxEntries) && (Count != 0xFFFF))
                return false;

            bool Any = false;

            for (var I = 0; I < MaxEntries; I++)
            {
                int Off = CatalogOffset + I * EntrySize;
                if (Off + EntrySize > Data.Length)
                    return false;

                byte Status = Data[Off];
                byte Parent = Data[Off + 1];
                if ((Status == 0) && (Parent == 0) && IsEmptyName(Data, Off + NameOffset))
                    return Any || (I == 0);

                if (!HasPlausibleName(Data, Off))
                    return false;

                if (((Status & DeletedFlag) != 0) || ((Parent & DeletedFlag) != 0))
                {
                    Any = true;
                    continue;
                }

                bool IsDir = Data[Off + NameOffset] == DirectoryPrefix;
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

        private static bool IsNord(byte[] Data)
        {
            if ((Data.Length >= 8) &&
                (Data[4] == (byte)'N') && (Data[5] == (byte)'O') &&
                (Data[6] == (byte)'R') && (Data[7] == (byte)'D'))
                return true;

            if (Data.Length >= 0xAA)
            {
                var Id = Encoding.ASCII.GetString(Data, 0xA0, 9);
                if (Id == "BY VOLAND")
                    return true;
            }

            return false;
        }

        private static bool IsAoDos(byte[] Data)
        {
            if (Data.Length >= 12)
            {
                var Id = Encoding.ASCII.GetString(Data, 4, 8);
                if (Id == " AO-DOS ")
                    return true;
            }

            return (Data[4] == 0x1A) &&
                   ((ReadU16(Data, 6) == 256) || (ReadU16(Data, 6) == 512));
        }

        private void ReadDirectory()
        {
            var Markers = new List<Subdir>();
            var RawFiles = new List<RawFile>();

            for (var I = 0; I < MaxEntries; I++)
            {
                int Off = CatalogOffset + I * EntrySize;
                if (Off + EntrySize > Data.Length)
                {
                    IsComplete = false;
                    break;
                }

                byte Status = Data[Off];
                byte Parent = Data[Off + 1];
                if ((Status == 0) && (Parent == 0) && IsEmptyName(Data, Off + NameOffset))
                    break;

                if (((Status & DeletedFlag) != 0) || ((Parent & DeletedFlag) != 0))
                    continue;

                bool IsDir = Data[Off + NameOffset] == DirectoryPrefix;
                int NameStart = Off + NameOffset + (IsDir ? 1 : 0);
                int NameBytes = NameLength - (IsDir ? 1 : 0);
                var Name = DecodeName(Data, NameStart, NameBytes);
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
                if (Status == 1)
                    Mode = 0x124u;  // 0444 (protected)
                else if (Status == 2)
                    Mode = 0;       // bad block

                RawFiles.Add(new RawFile
                {
                    Name = Name,
                    Parent = Parent,
                    StartBlock = Start,
                    Blocks = Blocks,
                    LengthBytes = LengthBytes,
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

                var Content = ReadFile(Raw.StartBlock, Raw.Blocks, Raw.LengthBytes);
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
                return; // MicroDOS/NORTON allow duplicate names; the first one wins.

            Files[Path] = File;
            if (!FilesByDir.TryGetValue(Dir, out var List))
            {
                List = new List<FileEntry>();
                FilesByDir[Dir] = List;
            }
            List.Add(File);
        }

        private byte[] ReadFile(int StartBlock, int Blocks, int LengthBytes)
        {
            long FullSize = (long)Blocks * BlockSize;
            long Computed = ((FullSize) & 0xFFFF0000L) + LengthBytes;
            long Size;

            if (Blocks == 0)
            {
                if (LengthBytes != 0)
                    IsComplete = false;
                Size = 0;
            }
            else if ((Computed <= 0) || (Computed > FullSize) || ((FullSize - Computed) >= BlockSize))
                Size = FullSize;
            else
                Size = Computed;

            if (Size == 0)
                return Array.Empty<byte>();

            long Offset = (long)StartBlock * BlockSize;
            if ((StartBlock < 0) || (Blocks < 0) ||
                ((long)StartBlock + Blocks > DiskBlocks) ||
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

        private static bool IsEmptyName(byte[] Data, int Offset)
        {
            bool Zero = true;
            bool Spaces = true;

            for (var I = 0; I < NameLength; I++)
            {
                byte B = Data[Offset + I];
                if (B != 0)
                    Zero = false;
                if (B != (byte)' ')
                    Spaces = false;
            }

            return Zero || Spaces;
        }

        private static bool HasPlausibleName(byte[] Data, int Offset)
        {
            bool IsDir = Data[Offset + NameOffset] == DirectoryPrefix;
            int NameStart = Offset + NameOffset + (IsDir ? 1 : 0);
            int NameBytes = NameLength - (IsDir ? 1 : 0);
            return !string.IsNullOrEmpty(DecodeName(Data, NameStart, NameBytes));
        }

        private static string DecodeName(byte[] Data, int Offset, int Length)
        {
            var Sb = new StringBuilder(Length);

            for (var I = 0; I < Length; I++)
            {
                byte B = Data[Offset + I];
                if (B == 0)
                    break;
                if (B < 0x20)
                    return null;
                if (B == DirectoryPrefix)
                {
                    Sb.Append('?');
                    continue;
                }

                Sb.Append(B < 0x80 ? (char)B : Koi8RHigh[B - 0x80]);
            }

            var Name = Sb.ToString().TrimEnd(' ');
            Name = Name.Replace('/', '_').Replace('\\', '_');
            return Name;
        }

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));
    }
}
