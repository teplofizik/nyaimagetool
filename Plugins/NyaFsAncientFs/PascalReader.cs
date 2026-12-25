using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only Apple Pascal (UCSD p-System) filesystem reader for Apple II
    /// 512-byte block volumes.  Supports DOS 3.3 sector-ordered .dsk/.do images
    /// and ProDOS block-ordered .po images, auto-detected from the directory at
    /// block 2.  Files are stored contiguously in a flat root directory of up to
    /// 77 entries with Pascal string names and packed date fields.
    /// </summary>
    public sealed class PascalReader : IFilesystemReader, IReadCompleteness, IRootFsInfo
    {
        private sealed class Node
        {
            public string Name;
            public string Path;
            public byte[] Content;
            public DateTime Modified;
            public ushort TypeWord;
            public ushort StartBlock;
            public ushort EndBlock;
            public ushort LastByte;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes =
            new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);

        public long VolumeBytes => Data.Length;
        public string VolumeName { get; }
        public int TotalBlocks { get; }
        public int DeclaredFileCount { get; }
        public int FileCount => Root.Children.Count;
        public bool ProDosOrder { get; }
        public string SectorOrder => ProDosOrder ? "prodos" : "dos33";
        public DateTime VolumeModified { get; }
        public bool IsComplete { get; private set; } = true;
        public int SkippedEntries { get; private set; }

        public PascalReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TrySelectOrder(this.Data, SourceName, out bool ProDosOrder))
                throw new InvalidOperationException("Not an Apple Pascal filesystem");

            this.ProDosOrder = ProDosOrder;
            byte[] Directory = ReadDirectory(this.Data, ProDosOrder);
            if (Directory == null)
                throw new InvalidOperationException("Incomplete Apple Pascal volume directory");

            VolumeName = DecodeName(Directory, 7, Directory[6]);
            TotalBlocks = PascalFormat.ReadU16(Directory, 0x0E);
            DeclaredFileCount = PascalFormat.ReadU16(Directory, 0x10);
            VolumeModified = PascalFormat.DecodeTimestamp(PascalFormat.ReadU16(Directory, 0x14));

            Root = new Node
            {
                Name = "",
                Path = "",
                Modified = VolumeModified
            };
            Nodes[""] = Root;
            BuildTree(Directory);
        }

        public static bool IsPascal(byte[] Data, string SourceName = null) =>
            TrySelectOrder(Data, SourceName, out _);

        public static bool IsPascal(byte[] Data, string SourceName, out bool ProDosOrder) =>
            TrySelectOrder(Data, SourceName, out ProDosOrder);

        public static byte[] ReadDirectory(byte[] Data, bool ProDosOrder)
        {
            var Result = new byte[PascalFormat.DirectoryBytes];
            for (int I = 0; I < PascalFormat.DirectoryBlockCount; I++)
            {
                byte[] Block = PascalFormat.ReadBlock(Data, ProDosOrder,
                    PascalFormat.DirectoryStartBlock + I);
                if (Block == null)
                    return null;
                Array.Copy(Block, 0, Result, I * PascalFormat.BlockSize, PascalFormat.BlockSize);
            }
            return Result;
        }

        private static bool TrySelectOrder(byte[] Data, string SourceName, out bool ProDosOrder)
        {
            ProDosOrder = false;
            if ((Data == null) ||
                (Data.Length < PascalFormat.FirstDataBlock * PascalFormat.BlockSize) ||
                ((Data.Length % PascalFormat.BlockSize) != 0))
                return false;

            int DosScore = ScoreOrder(Data, false);
            int ProDosScore = ScoreOrder(Data, true);
            if ((DosScore < 0) && (ProDosScore < 0))
                return false;

            bool PreferProDos = SourceName != null &&
                SourceName.EndsWith(".po", StringComparison.OrdinalIgnoreCase);

            if (DosScore < 0)
            {
                ProDosOrder = true;
                return true;
            }
            if (ProDosScore < 0)
            {
                ProDosOrder = false;
                return true;
            }

            if (PreferProDos)
                ProDosOrder = ProDosScore >= DosScore;
            else
                ProDosOrder = ProDosScore > DosScore;
            return true;
        }

        private static int ScoreOrder(byte[] Data, bool ProDosOrder)
        {
            byte[] Header = PascalFormat.ReadBlock(Data, ProDosOrder,
                PascalFormat.DirectoryStartBlock);
            if (Header == null)
                return -1;

            if (PascalFormat.ReadU16(Header, 0) != 0 ||
                PascalFormat.ReadU16(Header, 2) != PascalFormat.FirstDataBlock ||
                Header[4] != 0 || Header[5] != 0)
                return -1;

            int VolumeNameLength = Header[6];
            if ((VolumeNameLength < 1) || (VolumeNameLength > PascalFormat.MaxVolumeNameLength) ||
                !PascalFormat.IsPrintable(Header, 7, VolumeNameLength))
                return -1;

            int TotalBlocks = PascalFormat.ReadU16(Header, 0x0E);
            int FileCount = PascalFormat.ReadU16(Header, 0x10);
            if ((TotalBlocks < PascalFormat.FirstDataBlock) ||
                (TotalBlocks > Data.Length / PascalFormat.BlockSize) ||
                (FileCount > PascalFormat.MaxFiles))
                return -1;

            byte[] Directory = ReadDirectory(Data, ProDosOrder);
            if (Directory == null)
                return -1;

            int Score = 50;
            var Used = new bool[TotalBlocks];
            for (int I = 0; I < PascalFormat.FirstDataBlock && I < Used.Length; I++)
                Used[I] = true;

            for (int I = 0; I < FileCount; I++)
            {
                int Offset = (I + 1) * PascalFormat.EntrySize;
                if (Offset + PascalFormat.EntrySize > Directory.Length)
                {
                    Score -= 10;
                    continue;
                }

                int Start = PascalFormat.ReadU16(Directory, Offset);
                int End = PascalFormat.ReadU16(Directory, Offset + 2);
                int NameLength = Directory[Offset + 6];
                int LastByte = PascalFormat.ReadU16(Directory, Offset + 0x16);
                if ((Start < PascalFormat.FirstDataBlock) || (End < Start) ||
                    (End > TotalBlocks) ||
                    (NameLength < 1) || (NameLength > PascalFormat.MaxNameLength) ||
                    !PascalFormat.IsPrintable(Directory, Offset + 7, NameLength) ||
                    (LastByte > PascalFormat.BlockSize))
                {
                    Score -= 10;
                    continue;
                }

                if (End == Start)
                {
                    if (LastByte != 0)
                        Score -= 2;
                }
                else if (LastByte == 0)
                {
                    // Treated as a full last block by some tools, but the
                    // Apple Pascal operating system silently deletes such files.
                    Score -= 1;
                }

                for (int Block = Start; Block < End; Block++)
                {
                    if (Used[Block])
                    {
                        Score -= 4;
                        break;
                    }
                    Used[Block] = true;
                }

                Score += 10;
            }

            return (Score > 0) ? Score : -1;
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            return Node?.Content;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node != Root))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            foreach (var Child in Root.Children)
            {
                var Entry = new FilesystemEntry(
                    FilesystemItemType.File,
                    Child.Path,
                    0,
                    0,
                    0x1A4,
                    (uint)Child.Content.Length)
                {
                    Modified = Child.Modified
                };
                Result.Add(Entry);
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

        /// <summary>Returns the low-nibble Apple Pascal file type for a path, or -1.</summary>
        public int GetFileType(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? -1 : (Node.TypeWord & 0x0F);
        }

        public ushort GetFileTypeWord(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? (ushort)0 : Node.TypeWord;
        }

        public int GetFileStartBlock(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? -1 : Node.StartBlock;
        }

        public int GetFileEndBlock(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? -1 : Node.EndBlock;
        }

        public int GetFileLastByte(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? -1 : Node.LastByte;
        }

        private void BuildTree(byte[] Directory)
        {
            var Used = new bool[Math.Min(TotalBlocks, Data.Length / PascalFormat.BlockSize)];
            for (int I = 0; I < PascalFormat.FirstDataBlock && I < Used.Length; I++)
                Used[I] = true;

            for (int I = 0; I < DeclaredFileCount; I++)
            {
                int Offset = (I + 1) * PascalFormat.EntrySize;
                if (Offset + PascalFormat.EntrySize > Directory.Length)
                {
                    IsComplete = false;
                    SkippedEntries++;
                    continue;
                }

                int Start = PascalFormat.ReadU16(Directory, Offset);
                int End = PascalFormat.ReadU16(Directory, Offset + 2);
                int TypeWord = PascalFormat.ReadU16(Directory, Offset + 4);
                int NameLength = Directory[Offset + 6];
                int LastByte = PascalFormat.ReadU16(Directory, Offset + 0x16);
                ushort Date = PascalFormat.ReadU16(Directory, Offset + 0x18);

                if ((Start < PascalFormat.FirstDataBlock) || (End < Start) ||
                    (End > TotalBlocks) || (End > Data.Length / PascalFormat.BlockSize) ||
                    (NameLength < 1) || (NameLength > PascalFormat.MaxNameLength) ||
                    (LastByte > PascalFormat.BlockSize))
                {
                    IsComplete = false;
                    SkippedEntries++;
                    continue;
                }

                if ((End == Start) && (LastByte != 0))
                    IsComplete = false;

                long Size = 0;
                if (End > Start)
                {
                    int Last = (LastByte == 0) ? PascalFormat.BlockSize : LastByte;
                    Size = (long)(End - Start - 1) * PascalFormat.BlockSize + Last;
                }
                if (Size > Int32.MaxValue)
                {
                    IsComplete = false;
                    SkippedEntries++;
                    continue;
                }

                for (int Block = Start; Block < End; Block++)
                {
                    if (Used[Block])
                    {
                        IsComplete = false;
                        break;
                    }
                    Used[Block] = true;
                }

                var Content = new byte[(int)Size];
                int Written = 0;
                for (int Block = Start; (Block < End) && (Written < Content.Length); Block++)
                {
                    byte[] BlockData = PascalFormat.ReadBlock(Data, ProDosOrder, Block);
                    if (BlockData == null)
                    {
                        IsComplete = false;
                        break;
                    }
                    int Copy = Math.Min(PascalFormat.BlockSize, Content.Length - Written);
                    Array.Copy(BlockData, 0, Content, Written, Copy);
                    Written += Copy;
                }

                string Name = DecodeName(Directory, Offset + 7, NameLength);
                string Unique = Name;
                for (int Suffix = 2; Nodes.ContainsKey(Unique); Suffix++)
                {
                    Unique = Name + "~" + Suffix;
                    IsComplete = false;
                }

                var Child = new Node
                {
                    Name = Unique,
                    Path = Unique,
                    Content = Content,
                    Modified = PascalFormat.DecodeTimestamp(Date),
                    TypeWord = (ushort)TypeWord,
                    StartBlock = (ushort)Start,
                    EndBlock = (ushort)End,
                    LastByte = (ushort)LastByte
                };
                Root.Children.Add(Child);
                Nodes[Unique] = Child;
            }
        }

        private static string DecodeName(byte[] Data, int Offset, int Length)
        {
            if ((Length <= 0) || (Offset < 0) || (Offset + Length > Data.Length))
                return "";
            var Chars = new char[Length];
            for (int I = 0; I < Length; I++)
            {
                byte B = Data[Offset + I];
                if ((B >= 0x20) && (B <= 0x7E) && (B != '/') && (B != '\\'))
                    Chars[I] = (char)B;
                else
                    Chars[I] = '_';
            }
            return new string(Chars);
        }

        private Node Find(string Path)
        {
            string Key = Normalize(Path);
            if (Key.Length == 0)
                return Root;
            if (Key.IndexOf('/') >= 0)
                return null;
            return Nodes.TryGetValue(Key, out var Node) ? Node : null;
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }
    }
}
