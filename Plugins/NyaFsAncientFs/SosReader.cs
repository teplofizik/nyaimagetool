using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only Apple SOS / ProDOS filesystem reader.  The on-disk layout is
    /// the ProDOS/SOS hierarchical filesystem: 512-byte blocks, 39-byte
    /// directory entries, seedling/sapling/tree files with split block-pointer
    /// tables, sparse zero blocks and chained subdirectories.  Both ProDOS/SOS
    /// block order (.po) and Apple DOS 3.3 sector order (.dsk/.do) are detected
    /// and read transparently.
    /// </summary>
    public sealed class SosReader : IFilesystemReader, IReadCompleteness, IRootFsInfo, IDirectoryIdentity
    {
        private sealed class Node
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public int StorageType;
            public int FileType;
            public int AuxType;
            public int Access;
            public uint KeyBlock;
            public uint BlocksUsed;
            public uint Size;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes =
            new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        private readonly int DataBlocks;

        public long VolumeBytes => Data.Length;
        public string VolumeName { get; }
        public int TotalBlocks { get; }
        public int EntryLength { get; }
        public int EntriesPerBlock { get; }
        public int BitmapBlock { get; }
        public int DeclaredFileCount { get; }
        public int FileCount { get; private set; }
        public bool ProDosOrder { get; }
        public string SectorOrder => ProDosOrder ? "prodos" : "dos33";
        public bool HasSosSignature { get; }
        public DateTime VolumeCreated { get; }
        public DateTime VolumeModified { get; }
        public bool IsComplete { get; private set; } = true;
        public int SkippedEntries { get; private set; }

        public SosReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TrySelectOrder(this.Data, SourceName, false, out bool ProDosOrder))
                throw new InvalidOperationException("Not an Apple SOS / ProDOS filesystem");

            this.ProDosOrder = ProDosOrder;
            DataBlocks = this.Data.Length / SosFormat.BlockSize;

            byte[] DirectoryBlock = SosFormat.ReadBlock(this.Data, ProDosOrder,
                SosFormat.VolumeDirectoryBlock);
            if (DirectoryBlock == null)
                throw new InvalidOperationException("Incomplete SOS volume directory");
            int Header = 4;

            VolumeName = DecodeName(DirectoryBlock, Header + 1, DirectoryBlock[Header] & 0x0F);
            int VolumeNameLength = DirectoryBlock[Header] & 0x0F;
            int HeaderEntryLength = DirectoryBlock[Header + 0x1F];
            int HeaderEntriesPerBlock = DirectoryBlock[Header + 0x20];
            if ((VolumeNameLength < 1) || (VolumeNameLength > SosFormat.MaxNameLength) ||
                (HeaderEntryLength < SosFormat.EntryLength) ||
                (HeaderEntriesPerBlock < 1) ||
                (4 + HeaderEntryLength * HeaderEntriesPerBlock > SosFormat.BlockSize))
                throw new InvalidOperationException("Not an Apple SOS / ProDOS filesystem");

            EntryLength = HeaderEntryLength;
            EntriesPerBlock = HeaderEntriesPerBlock;
            DeclaredFileCount = SosFormat.ReadU16(DirectoryBlock, Header + 0x21);
            BitmapBlock = SosFormat.ReadU16(DirectoryBlock, Header + 0x23);
            TotalBlocks = SosFormat.ReadU16(DirectoryBlock, Header + 0x25);
            HasSosSignature = DirectoryBlock[Header + 0x10] == 0x75;
            VolumeCreated = SosFormat.DecodeTimestamp(SosFormat.ReadU32(DirectoryBlock, Header + 0x18));
            VolumeModified = SosFormat.DecodeTimestamp(SosFormat.ReadU32(DirectoryBlock, Header + 0x12));
            int Access = DirectoryBlock[Header + 0x1E];

            Root = new Node
            {
                Name = VolumeName,
                Path = "",
                IsDirectory = true,
                StorageType = SosFormat.StorageVolumeHeader,
                FileType = SosFormat.FileTypeDirectory,
                Access = Access,
                KeyBlock = SosFormat.VolumeDirectoryBlock,
                Created = VolumeCreated,
                Modified = (VolumeModified != DateTime.MinValue) ? VolumeModified : VolumeCreated
            };
            Nodes[""] = Root;

            var VisitedDirectories = new HashSet<uint> { SosFormat.VolumeDirectoryBlock };
            BuildDirectory(Root, true, VisitedDirectories, 0);
        }

        public static bool IsSos(byte[] Data, string SourceName = null) =>
            TrySelectOrder(Data, SourceName, true, out _);

        public static bool IsSos(byte[] Data, string SourceName, out bool ProDosOrder) =>
            TrySelectOrder(Data, SourceName, true, out ProDosOrder);

        private static bool TrySelectOrder(byte[] Data, string SourceName,
            bool RequireSignature, out bool ProDosOrder)
        {
            ProDosOrder = false;
            if ((Data == null) || (Data.Length < 8 * SosFormat.BlockSize) ||
                ((Data.Length % SosFormat.BlockSize) != 0))
                return false;

            int DosScore = ScoreOrder(Data, false, RequireSignature);
            int ProDosScore = ScoreOrder(Data, true, RequireSignature);
            if ((DosScore < 0) && (ProDosScore < 0))
                return false;

            bool PreferProDos = SourceName != null &&
                (SourceName.EndsWith(".po", StringComparison.OrdinalIgnoreCase) ||
                 SourceName.EndsWith(".prodos", StringComparison.OrdinalIgnoreCase));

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

        private static int ScoreOrder(byte[] Data, bool ProDosOrder, bool RequireSignature)
        {
            if (!ProDosOrder && ((Data.Length % (SosFormat.SectorsPerTrack * SosFormat.SectorSize)) != 0))
                return -1;

            byte[] Block = SosFormat.ReadBlock(Data, ProDosOrder, SosFormat.VolumeDirectoryBlock);
            if (Block == null)
                return -1;
            if (SosFormat.ReadU16(Block, 0) != 0)
                return -1;
            int NextBlock = SosFormat.ReadU16(Block, 2);
            if ((NextBlock == 1) || (NextBlock == 2))
                return -1;

            int Header = 4;
            int Type = Block[Header] >> 4;
            int NameLength = Block[Header] & 0x0F;
            if ((Type != SosFormat.StorageVolumeHeader) ||
                (NameLength < 1) || (NameLength > SosFormat.MaxNameLength) ||
                !SosFormat.IsPrintable(Block, Header + 1, NameLength))
                return -1;

            byte Marker = Block[Header + 0x10];
            bool HasSignature = (Marker == 0x75);
            if (RequireSignature && !HasSignature)
                return -1;

            int EntryLength = Block[Header + 0x1F];
            int EntriesPerBlock = Block[Header + 0x20];
            if ((EntryLength < SosFormat.EntryLength) || (EntriesPerBlock < 1) ||
                (4 + EntryLength * EntriesPerBlock > SosFormat.BlockSize))
                return -1;

            int FileCount = SosFormat.ReadU16(Block, Header + 0x21);
            int BitmapBlock = SosFormat.ReadU16(Block, Header + 0x23);
            int TotalBlocks = SosFormat.ReadU16(Block, Header + 0x25);
            int Capacity = Data.Length / SosFormat.BlockSize;
            if ((TotalBlocks < 8) || (TotalBlocks > Capacity) ||
                (BitmapBlock < 2) || (BitmapBlock >= TotalBlocks))
                return -1;

            int BitmapBlocks = (TotalBlocks + 4095) / 4096;
            if (BitmapBlock + BitmapBlocks > TotalBlocks)
                return -1;

            int Score = HasSignature ? 250 : 50;

            // Score the first entries of the root directory chain.
            int DirBlock = SosFormat.VolumeDirectoryBlock;
            var Visited = new HashSet<int>();
            for (int Chain = 0; Chain < 16; Chain++)
            {
                if ((DirBlock < 2) || (DirBlock >= TotalBlocks) || !Visited.Add(DirBlock))
                {
                    Score -= 20;
                    break;
                }
                byte[] Raw = (DirBlock == SosFormat.VolumeDirectoryBlock)
                    ? Block
                    : SosFormat.ReadBlock(Data, ProDosOrder, DirBlock);
                if (Raw == null)
                {
                    Score -= 20;
                    break;
                }
                bool First = (Chain == 0);
                int Start = 4 + (First ? EntryLength : 0);
                int Count = EntriesPerBlock - (First ? 1 : 0);
                for (int I = 0; I < Count; I++)
                {
                    int Offset = Start + I * EntryLength;
                    if (Offset + SosFormat.EntryLength > SosFormat.BlockSize)
                        break;
                    byte FirstByte = Raw[Offset];
                    if (FirstByte == 0)
                        continue;
                    int Storage = FirstByte >> 4;
                    int EntryNameLength = FirstByte & 0x0F;
                    if ((EntryNameLength < 1) || (EntryNameLength > SosFormat.MaxNameLength) ||
                        !SosFormat.IsPrintable(Raw, Offset + 1, EntryNameLength))
                    {
                        Score -= 10;
                        continue;
                    }
                    if ((Storage == SosFormat.StorageSeedling) ||
                        (Storage == SosFormat.StorageSapling) ||
                        (Storage == SosFormat.StorageTree) ||
                        (Storage == SosFormat.StorageDirectory))
                    {
                        uint Key = SosFormat.ReadU16(Raw, Offset + 17);
                        if ((Key < 2) || (Key >= TotalBlocks))
                            Score -= 4;
                        else
                            Score += 8;
                    }
                    else
                    {
                        Score -= 6;
                    }
                }
                if (First)
                    DirBlock = SosFormat.ReadU16(Raw, 2);
                else
                    DirBlock = SosFormat.ReadU16(Raw, 2);
                if (DirBlock == 0)
                    break;
            }

            return (Score > 0) ? Score : -1;
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || Node.IsDirectory)
                return null;
            if (Node.Content != null)
                return Node.Content;

            byte[] Result = ReadFile(Node);
            Node.Content = Result;
            return Result;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || !Node.IsDirectory)
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                var Entry = new FilesystemEntry(
                    Child.IsDirectory ? FilesystemItemType.Directory : FilesystemItemType.File,
                    Child.Path,
                    0,
                    0,
                    GetMode(Child),
                    Child.IsDirectory ? 0u : Child.Size)
                {
                    Created = Child.Created,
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
            Mode = GetMode(Root);
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || !Node.IsDirectory)
                return null;
            return "sos:" + Node.KeyBlock;
        }

        /// <summary>Returns the raw SOS/ProDOS file type byte, or -1 when not found.</summary>
        public int GetFileType(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? -1 : Node.FileType;
        }

        /// <summary>Returns the auxiliary type word, or -1 when not found.</summary>
        public int GetAuxType(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? -1 : Node.AuxType;
        }

        /// <summary>Returns the raw access flags byte, or -1 when not found.</summary>
        public int GetAccessFlags(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? -1 : Node.Access;
        }

        public int GetFileStorageType(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? -1 : Node.StorageType;
        }

        private static uint GetMode(Node Node)
        {
            bool Writable = (Node.Access & 0x02) != 0;
            if (Node.IsDirectory)
                return Writable ? 0x1EDu : 0x16Du;
            return Writable ? 0x1A4u : 0x124u;
        }

        private void BuildDirectory(Node Directory, bool IsRoot, HashSet<uint> VisitedDirectories, int Depth)
        {
            if (Depth > 64)
            {
                MarkIncomplete();
                return;
            }

            int El = EntryLength;
            int Epb = EntriesPerBlock;
            int ExpectedCount = IsRoot ? DeclaredFileCount : 0;
            uint FirstBlock = Directory.KeyBlock;

            if (!IsRoot)
            {
                byte[] HeaderBlock = SosFormat.ReadBlock(Data, ProDosOrder, (int)FirstBlock);
                if (HeaderBlock == null)
                {
                    MarkIncomplete();
                    return;
                }
                int H = 4;
                int HeaderStorage = HeaderBlock[H] >> 4;
                if (HeaderStorage != SosFormat.StorageDirectoryHeader)
                    MarkIncomplete();
                int HeaderEl = HeaderBlock[H + 0x1F];
                int HeaderEpb = HeaderBlock[H + 0x20];
                if ((HeaderEl >= SosFormat.EntryLength) && (HeaderEpb >= 1) &&
                    (4 + HeaderEl * HeaderEpb <= SosFormat.BlockSize))
                {
                    El = HeaderEl;
                    Epb = HeaderEpb;
                }
                else
                {
                    MarkIncomplete();
                }
                ExpectedCount = SosFormat.ReadU16(HeaderBlock, H + 0x21);
            }

            var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int ActiveEntries = 0;
            int ChainBlock = SosFormat.VolumeDirectoryBlock;
            if (!IsRoot)
                ChainBlock = (int)FirstBlock;
            var ChainVisited = new HashSet<int>();
            uint PreviousBlock = 0;

            while (ChainBlock != 0)
            {
                if ((ChainBlock < 2) || (ChainBlock >= TotalBlocks) ||
                    (ChainBlock >= DataBlocks) || !ChainVisited.Add(ChainBlock))
                {
                    MarkIncomplete();
                    break;
                }

                byte[] Raw = SosFormat.ReadBlock(Data, ProDosOrder, ChainBlock);
                if (Raw == null)
                {
                    MarkIncomplete();
                    break;
                }

                int Prev = SosFormat.ReadU16(Raw, 0);
                int Next = SosFormat.ReadU16(Raw, 2);
                if ((ChainBlock == FirstBlock) && (Prev != 0))
                    MarkIncomplete();
                else if ((ChainBlock != FirstBlock) && (Prev != PreviousBlock))
                    MarkIncomplete();

                bool First = (ChainBlock == (int)FirstBlock);
                int Start = 4 + (First ? El : 0);
                int Count = Epb - (First ? 1 : 0);
                for (int I = 0; I < Count; I++)
                {
                    int Offset = Start + I * El;
                    if (Offset + SosFormat.EntryLength > SosFormat.BlockSize)
                        break;

                    byte FirstByte = Raw[Offset];
                    if (FirstByte == 0)
                        continue;

                    int Storage = FirstByte >> 4;
                    int NameLength = FirstByte & 0x0F;
                    if ((NameLength < 1) || (NameLength > SosFormat.MaxNameLength) ||
                        !SosFormat.IsPrintable(Raw, Offset + 1, NameLength))
                    {
                        MarkIncomplete();
                        SkippedEntries++;
                        continue;
                    }

                    string Name = SanitizeName(DecodeName(Raw, Offset + 1, NameLength));
                    if (Name.Length == 0)
                    {
                        MarkIncomplete();
                        SkippedEntries++;
                        continue;
                    }

                    if (Storage == SosFormat.StorageDirectory)
                    {
                        int Access = Raw[Offset + 30];
                        uint KeyBlock = SosFormat.ReadU16(Raw, Offset + 17);
                        ushort BlocksUsed = SosFormat.ReadU16(Raw, Offset + 19);
                        int FileType = Raw[Offset + 16];
                        if (FileType != SosFormat.FileTypeDirectory)
                            MarkIncomplete();

                        string Unique = MakeUniqueName(Name, Names, out bool Dup);
                        if (Dup)
                            MarkIncomplete();

                        var Child = new Node
                        {
                            Name = Unique,
                            Path = Combine(Directory.Path, Unique),
                            IsDirectory = true,
                            StorageType = Storage,
                            FileType = FileType,
                            AuxType = SosFormat.ReadU16(Raw, Offset + 31),
                            Access = Access,
                            KeyBlock = KeyBlock,
                            BlocksUsed = BlocksUsed,
                            Size = 0,
                            Created = SosFormat.DecodeTimestamp(SosFormat.ReadU32(Raw, Offset + 24)),
                            Modified = SosFormat.DecodeTimestamp(SosFormat.ReadU32(Raw, Offset + 33))
                        };
                        Directory.Children.Add(Child);
                        Nodes[Child.Path] = Child;
                        ActiveEntries++;

                        if ((KeyBlock < 2) || (KeyBlock >= TotalBlocks) ||
                            (KeyBlock >= DataBlocks))
                        {
                            MarkIncomplete();
                        }
                        else if (!VisitedDirectories.Add(KeyBlock))
                        {
                            MarkIncomplete();
                        }
                        else
                        {
                            BuildDirectory(Child, false, VisitedDirectories, Depth + 1);
                        }
                    }
                    else if ((Storage == SosFormat.StorageSeedling) ||
                             (Storage == SosFormat.StorageSapling) ||
                             (Storage == SosFormat.StorageTree))
                    {
                        uint KeyBlock = SosFormat.ReadU16(Raw, Offset + 17);
                        ushort BlocksUsed = SosFormat.ReadU16(Raw, Offset + 19);
                        uint Size = SosFormat.ReadU24(Raw, Offset + 21);
                        int FileType = Raw[Offset + 16];
                        int Access = Raw[Offset + 30];
                        ushort Aux = SosFormat.ReadU16(Raw, Offset + 31);

                        string Unique = MakeUniqueName(Name, Names, out bool Dup);
                        if (Dup)
                            MarkIncomplete();

                        var Child = new Node
                        {
                            Name = Unique,
                            Path = Combine(Directory.Path, Unique),
                            IsDirectory = false,
                            StorageType = Storage,
                            FileType = FileType,
                            AuxType = Aux,
                            Access = Access,
                            KeyBlock = KeyBlock,
                            BlocksUsed = BlocksUsed,
                            Size = Size,
                            Created = SosFormat.DecodeTimestamp(SosFormat.ReadU32(Raw, Offset + 24)),
                            Modified = SosFormat.DecodeTimestamp(SosFormat.ReadU32(Raw, Offset + 33))
                        };
                        if ((KeyBlock < 2) || (KeyBlock >= TotalBlocks) ||
                            (KeyBlock >= DataBlocks) ||
                            (Size > SosFormat.MaxFileSize))
                            MarkIncomplete();
                        Directory.Children.Add(Child);
                        Nodes[Child.Path] = Child;
                        ActiveEntries++;
                        FileCount++;
                    }
                    else
                    {
                        MarkIncomplete();
                        SkippedEntries++;
                        continue;
                    }
                }

                PreviousBlock = (uint)ChainBlock;
                if ((Next == 1) || (Next == 2))
                {
                    MarkIncomplete();
                    break;
                }
                ChainBlock = Next;
            }

            if (ActiveEntries != ExpectedCount)
                MarkIncomplete();
        }

        private static string MakeUniqueName(string Name, HashSet<string> Names, out bool Duplicate)
        {
            Duplicate = false;
            string Unique = Name;
            for (int Suffix = 2; Names.Contains(Unique); Suffix++)
            {
                Unique = Name + "~" + Suffix;
                Duplicate = true;
            }
            Names.Add(Unique);
            return Unique;
        }

        private byte[] ReadFile(Node Node)
        {
            int Length = (int)Node.Size;
            var Result = new byte[Length];
            int Written = 0;

            if (Node.StorageType == SosFormat.StorageSeedling)
            {
                CopyDataBlock(Node.KeyBlock, Result, ref Written);
            }
            else if (Node.StorageType == SosFormat.StorageSapling)
            {
                ReadIndexBlock(Node.KeyBlock, Result, ref Written);
            }
            else if (Node.StorageType == SosFormat.StorageTree)
            {
                byte[] Master = SosFormat.ReadBlock(Data, ProDosOrder, (int)Node.KeyBlock);
                if ((Master == null) || (Node.KeyBlock < 2) || (Node.KeyBlock >= TotalBlocks) ||
                    (Node.KeyBlock >= DataBlocks))
                {
                    MarkIncomplete();
                }
                else
                {
                    for (int I = 0; (I < 128) && (Written < Length); I++)
                    {
                        uint IndexBlock = (uint)(Master[I] | (Master[256 + I] << 8));
                        if (IndexBlock == 0)
                        {
                            AdvanceZero(Result, ref Written, 256 * SosFormat.BlockSize);
                            continue;
                        }
                        ReadIndexBlock(IndexBlock, Result, ref Written);
                    }
                }
            }
            return Result;
        }

        private void ReadIndexBlock(uint Block, byte[] Result, ref int Written)
        {
            if (Written >= Result.Length)
                return;
            byte[] Index = ((Block < 2) || (Block >= TotalBlocks) || (Block >= DataBlocks))
                ? null
                : SosFormat.ReadBlock(Data, ProDosOrder, (int)Block);
            if (Index == null)
            {
                MarkIncomplete();
                return;
            }
            for (int I = 0; (I < 256) && (Written < Result.Length); I++)
            {
                uint DataBlock = (uint)(Index[I] | (Index[256 + I] << 8));
                CopyDataBlock(DataBlock, Result, ref Written);
            }
        }

        private void CopyDataBlock(uint Block, byte[] Result, ref int Written)
        {
            if (Written >= Result.Length)
                return;
            int Chunk = Math.Min(SosFormat.BlockSize, Result.Length - Written);
            if (Block == 0)
            {
                // Sparse block: Result is already zero-filled.
                Written += Chunk;
                return;
            }
            if ((Block < 2) || (Block >= TotalBlocks) || (Block >= DataBlocks) ||
                !SosFormat.CopyBlock(Data, ProDosOrder, (int)Block, Result, Written, Chunk))
            {
                MarkIncomplete();
                Written += Chunk;
                return;
            }
            Written += Chunk;
        }

        private static void AdvanceZero(byte[] Result, ref int Written, int Count)
        {
            if (Written >= Result.Length)
                return;
            int Chunk = Math.Min(Count, Result.Length - Written);
            Written += Chunk;
        }

        private void MarkIncomplete()
        {
            IsComplete = false;
        }

        private static string DecodeName(byte[] Data, int Offset, int Length)
        {
            if ((Length <= 0) || (Offset < 0) || (Offset + Length > Data.Length))
                return "";
            var Chars = new char[Length];
            for (int I = 0; I < Length; I++)
                Chars[I] = (char)Data[Offset + I];
            return new string(Chars);
        }

        private static string SanitizeName(string Name)
        {
            var Chars = Name.ToCharArray();
            for (int I = 0; I < Chars.Length; I++)
            {
                char C = Chars[I];
                if ((C < 0x20) || (C > 0x7E) || (C == '/') || (C == '\\'))
                    Chars[I] = '_';
            }
            return new string(Chars);
        }

        private Node Find(string Path)
        {
            string Key = Normalize(Path);
            return Nodes.TryGetValue(Key, out var Node) ? Node : null;
        }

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
