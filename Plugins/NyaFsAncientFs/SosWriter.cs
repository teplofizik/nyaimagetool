using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh Apple SOS / ProDOS filesystem volume.  Supports nested
    /// directories, seedling/sapling/tree file storage, sparse zero blocks,
    /// 39-byte directory entries, a correct free-block bitmap (1 = free),
    /// DOS 3.3 sector order (.dsk, default) and ProDOS block order (.po).
    /// </summary>
    public sealed class SosWriter : Writer
    {
        private sealed class EntryNode
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public byte[] Content;
            public List<FileRange> Ranges = new List<FileRange>();
            public uint Size;
            public int FileType;
            public int AuxType = 0;
            public uint Mode;
            public DateTime Created;
            public DateTime Modified;
            public int StorageType;
            public uint KeyBlock;
            public uint BlocksUsed;
            public readonly List<int> DirBlocks = new List<int>();
            public readonly List<EntryNode> Children = new List<EntryNode>();
            public EntryNode Parent;
            public int EntryBlock;
            public int EntrySlot;
        }

        private readonly long VolumeBytes;
        private readonly string VolumeName;
        private readonly bool ProDosOrder;
        private readonly string TypeOption;
        private readonly int EntriesPerBlock;
        private readonly SparsePolicy SparseFiles;
        private readonly bool ConfigValid;

        private byte[] FsData;

        public SosWriter(long VolumeBytes, string VolumeName = "SOSVOL",
            bool ProDosOrder = false, string FileType = "auto",
            int EntriesPerBlock = 13, SparsePolicy SparseFiles = SparsePolicy.Auto)
        {
            this.VolumeBytes = VolumeBytes;
            this.VolumeName = SosFormat.NormalizeName(VolumeName);
            this.ProDosOrder = ProDosOrder;
            this.TypeOption = (FileType ?? "auto").Trim().ToLowerInvariant();
            this.EntriesPerBlock = EntriesPerBlock;
            this.SparseFiles = SparseFiles;

            long Blocks = VolumeBytes / SosFormat.BlockSize;
            ConfigValid = (VolumeBytes >= 8L * SosFormat.BlockSize) &&
                ((VolumeBytes % SosFormat.BlockSize) == 0) &&
                (Blocks <= SosFormat.MaxBlocks) &&
                (this.VolumeName != null) &&
                ((EntriesPerBlock == 12) || (EntriesPerBlock == 13)) &&
                IsKnownTypeOption(this.TypeOption) &&
                ((SparseFiles == SparsePolicy.Auto) ||
                 (SparseFiles == SparsePolicy.Generate) ||
                 (SparseFiles == SparsePolicy.Dense));
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        /// <summary>
        /// Volume size: explicit sos.blocks option, otherwise FsSize when set
        /// and valid, otherwise the standard 280-block (140 KiB) disk.
        /// Returns zero for an explicitly invalid size.
        /// </summary>
        public static long ImageSize(LinuxFilesystem Fs)
        {
            string Text = Fs?.GetFilesystemOption("sos", "blocks", null);
            if (!String.IsNullOrEmpty(Text))
            {
                if (!Int32.TryParse(Text, out int Blocks) ||
                    (Blocks < 8) || (Blocks > SosFormat.MaxBlocks))
                    return 0;
                return (long)Blocks * SosFormat.BlockSize;
            }

            if ((Fs != null) && (Fs.FsSize > 0))
            {
                if ((Fs.FsSize % SosFormat.BlockSize) != 0)
                    return 0;
                long Blocks = Fs.FsSize / SosFormat.BlockSize;
                if ((Blocks < 8) || (Blocks > SosFormat.MaxBlocks))
                    return 0;
                return Fs.FsSize;
            }

            return 280L * SosFormat.BlockSize;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs) => TryBuild(Fs, out _);

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryBuild(Fs, out byte[] Image))
                throw new InvalidOperationException(
                    "Apple SOS writer supports regular files and directories with valid " +
                    "1..15 character names, a free block map and enough volume blocks");
            FsData = Image;
        }

        private bool TryBuild(LinuxFilesystem Fs, out byte[] OutImage)
        {
            OutImage = null;
            if (!ConfigValid || (Fs == null) || (Fs.Fs?.Root == null))
                return false;

            int TotalBlocks = (int)(VolumeBytes / SosFormat.BlockSize);
            int BitmapBlocks = (TotalBlocks + 4095) / 4096;
            int BitmapStart = SosFormat.BitmapBlock;
            int FirstFree = BitmapStart + BitmapBlocks;
            if (FirstFree > TotalBlocks)
                return false;

            var Root = new EntryNode
            {
                Name = VolumeName,
                Path = "",
                IsDirectory = true,
                StorageType = SosFormat.StorageVolumeHeader,
                FileType = SosFormat.FileTypeDirectory,
                Mode = (Fs.Fs.Root.Mode != 0) ? Fs.Fs.Root.Mode : 0x1ED
            };
            Root.DirBlocks.AddRange(new[] { 2, 3, 4, 5 });
            Root.KeyBlock = 2;
            Root.BlocksUsed = 4;

            if (!CollectChildren(Fs.Fs.Root, Root, 0))
                return false;
            if (Root.Children.Count > 4 * EntriesPerBlock - 1)
                return false;

            byte[] Logical = new byte[TotalBlocks * SosFormat.BlockSize];
            bool[] Used = new bool[TotalBlocks];
            for (int I = 0; I < FirstFree; I++)
                Used[I] = true;

            int NextBlock = FirstFree;
            if (!AllocateDirectories(Root, ref NextBlock, TotalBlocks, Used))
                return false;
            if (!AllocateFiles(Root, Logical, Used, ref NextBlock, TotalBlocks))
                return false;

            uint VolumeDate = LatestTimestamp(Root);
            if (VolumeDate == 0)
                VolumeDate = SosFormat.EncodeTimestamp(DateTime.Now);

            if (!WriteDirectory(Root, true, Logical, TotalBlocks, EntriesPerBlock, VolumeDate))
                return false;

            // Volume bitmap: bit 1 means free, MSB-first byte order.
            byte[] Bitmap = new byte[BitmapBlocks * SosFormat.BlockSize];
            for (int I = 0; I < TotalBlocks; I++)
            {
                if (!Used[I])
                    Bitmap[I >> 3] |= (byte)(0x80 >> (I & 7));
            }
            Array.Copy(Bitmap, 0, Logical, BitmapStart * SosFormat.BlockSize, Bitmap.Length);

            if (ProDosOrder)
            {
                OutImage = Logical;
                return true;
            }

            var Image = new byte[Logical.Length];
            var Block = new byte[SosFormat.BlockSize];
            for (int I = 0; I < TotalBlocks; I++)
            {
                Array.Copy(Logical, I * SosFormat.BlockSize, Block, 0, SosFormat.BlockSize);
                SosFormat.WriteBlock(Image, false, I, Block);
            }
            OutImage = Image;
            return true;
        }

        private bool CollectChildren(Dir Source, EntryNode Parent, int Depth)
        {
            if (Depth > 64)
                return false;

            var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var Item in Source.Items)
            {
                if (Item == null)
                    return false;
                string Name = SosFormat.NormalizeName(Item.ShortFilename);
                if (Name == null)
                    return false;
                if (!Names.Add(Name))
                    return false;

                if (Item is Dir SourceDir)
                {
                    var Child = new EntryNode
                    {
                        Name = Name,
                        Path = Combine(Parent.Path, Name),
                        IsDirectory = true,
                        StorageType = SosFormat.StorageDirectory,
                        FileType = SosFormat.FileTypeDirectory,
                        Mode = (SourceDir.Mode != 0) ? SourceDir.Mode : 0x1ED,
                        Created = SourceDir.Created,
                        Modified = SourceDir.Modified,
                        Parent = Parent
                    };
                    Parent.Children.Add(Child);
                    if (!CollectChildren(SourceDir, Child, Depth + 1))
                        return false;
                }
                else if (Item is File SourceFile)
                {
                    byte[] Content = SourceFile.Content ?? Array.Empty<byte>();
                    if (Content.Length > SosFormat.MaxFileSize)
                        return false;
                    var Child = new EntryNode
                    {
                        Name = Name,
                        Path = Combine(Parent.Path, Name),
                        IsDirectory = false,
                        Content = Content,
                        Size = (uint)Content.Length,
                        StorageType = SosFormat.StorageSeedling,
                        FileType = ResolveFileType(Name, TypeOption),
                        Mode = SourceFile.Mode,
                        Created = SourceFile.Created,
                        Modified = SourceFile.Modified,
                        Parent = Parent
                    };
                    if (SourceFile.FileRanges != null)
                        Child.Ranges.AddRange(SourceFile.FileRanges);
                    Parent.Children.Add(Child);
                }
                else
                {
                    return false;
                }
            }
            return true;
        }

        private bool AllocateDirectories(EntryNode Dir, ref int NextBlock,
            int TotalBlocks, bool[] Used)
        {
            foreach (var Child in Dir.Children)
            {
                if (!Child.IsDirectory)
                    continue;
                int BlocksNeeded = Math.Max(1,
                    (Child.Children.Count + 1 + EntriesPerBlock - 1) / EntriesPerBlock);
                if (NextBlock + BlocksNeeded > TotalBlocks)
                    return false;
                for (int I = 0; I < BlocksNeeded; I++)
                {
                    Child.DirBlocks.Add(NextBlock);
                    Used[NextBlock] = true;
                    NextBlock++;
                }
                Child.KeyBlock = (uint)Child.DirBlocks[0];
                Child.BlocksUsed = (uint)BlocksNeeded;
                if (!AllocateDirectories(Child, ref NextBlock, TotalBlocks, Used))
                    return false;
            }
            return true;
        }

        private bool AllocateFiles(EntryNode Dir, byte[] Logical, bool[] Used,
            ref int NextBlock, int TotalBlocks)
        {
            foreach (var Child in Dir.Children)
            {
                if (Child.IsDirectory)
                {
                    if (!AllocateFiles(Child, Logical, Used, ref NextBlock, TotalBlocks))
                        return false;
                    continue;
                }
                if (!AllocateFile(Child, Logical, Used, ref NextBlock, TotalBlocks))
                    return false;
            }
            return true;
        }

        private bool AllocateFile(EntryNode Node, byte[] Logical, bool[] Used,
            ref int NextBlock, int TotalBlocks)
        {
            int Length = Node.Content.Length;
            int LogicalBlocks = Math.Max(1, (Length + SosFormat.BlockSize - 1) / SosFormat.BlockSize);
            FileRangeKind[] Kinds = FileRangeUtil.BuildBlockKinds(Node.Content, Length,
                SosFormat.BlockSize, Node.Ranges, SparseFiles);

            if (Length <= SosFormat.BlockSize)
            {
                int Block = NextBlock++;
                if (Block >= TotalBlocks)
                    return false;
                Used[Block] = true;
                Node.StorageType = SosFormat.StorageSeedling;
                Node.KeyBlock = (uint)Block;
                Node.BlocksUsed = 1;
                WriteContentBlock(Logical, Block, Node.Content, 0);
                return true;
            }

            if (Length <= 131072)
            {
                int IndexBlock = NextBlock++;
                if (IndexBlock >= TotalBlocks)
                    return false;
                Used[IndexBlock] = true;
                Node.StorageType = SosFormat.StorageSapling;
                Node.KeyBlock = (uint)IndexBlock;
                int BlocksUsed = 1;
                for (int I = 0; I < LogicalBlocks; I++)
                {
                    bool Sparse = (I > 0) && (Kinds[I] != FileRangeKind.Data);
                    if (Sparse)
                    {
                        WritePointer(Logical, IndexBlock, 256, I, 0);
                        continue;
                    }
                    int DataBlock = NextBlock++;
                    if (DataBlock >= TotalBlocks)
                        return false;
                    Used[DataBlock] = true;
                    BlocksUsed++;
                    WriteContentBlock(Logical, DataBlock, Node.Content, I);
                    WritePointer(Logical, IndexBlock, 256, I, DataBlock);
                }
                Node.BlocksUsed = (uint)BlocksUsed;
                return true;
            }

            int Chunks = (LogicalBlocks + 255) / 256;
            if (Chunks > 128)
                return false;
            int MasterBlock = NextBlock++;
            if (MasterBlock >= TotalBlocks)
                return false;
            Used[MasterBlock] = true;
            Node.StorageType = SosFormat.StorageTree;
            Node.KeyBlock = (uint)MasterBlock;
            int TotalUsed = 1;
            for (int Chunk = 0; Chunk < Chunks; Chunk++)
            {
                int IndexBlock = NextBlock++;
                if (IndexBlock >= TotalBlocks)
                    return false;
                Used[IndexBlock] = true;
                TotalUsed++;
                WritePointer(Logical, MasterBlock, 256, Chunk, IndexBlock);
                for (int J = 0; J < 256; J++)
                {
                    int LogicalIndex = Chunk * 256 + J;
                    if (LogicalIndex >= LogicalBlocks)
                        break;
                    bool Sparse = (LogicalIndex > 0) &&
                        (Kinds[LogicalIndex] != FileRangeKind.Data);
                    if (Sparse)
                    {
                        WritePointer(Logical, IndexBlock, 256, J, 0);
                        continue;
                    }
                    int DataBlock = NextBlock++;
                    if (DataBlock >= TotalBlocks)
                        return false;
                    Used[DataBlock] = true;
                    TotalUsed++;
                    WriteContentBlock(Logical, DataBlock, Node.Content, LogicalIndex);
                    WritePointer(Logical, IndexBlock, 256, J, DataBlock);
                }
            }
            Node.BlocksUsed = (uint)TotalUsed;
            return true;
        }

        private static void WriteContentBlock(byte[] Logical, int Block, byte[] Content, int Index)
        {
            int Source = Index * SosFormat.BlockSize;
            if ((Content == null) || (Source >= Content.Length))
                return;
            int Copy = Math.Min(SosFormat.BlockSize, Content.Length - Source);
            Array.Copy(Content, Source, Logical, Block * SosFormat.BlockSize, Copy);
        }

        private static void WritePointer(byte[] Logical, int Block, int Count, int Index, int Pointer)
        {
            int Offset = Block * SosFormat.BlockSize;
            Logical[Offset + Index] = (byte)(Pointer & 0xFF);
            Logical[Offset + Count + Index] = (byte)((Pointer >> 8) & 0xFF);
        }

        private bool WriteDirectory(EntryNode Dir, bool IsRoot, byte[] Logical,
            int TotalBlocks, int Epb, uint VolumeDate)
        {
            if (Dir.DirBlocks.Count == 0)
                return false;
            int El = SosFormat.EntryLength;
            int Capacity = Dir.DirBlocks.Count * Epb - 1;
            if (Dir.Children.Count > Capacity)
                return false;

            // Link the directory blocks and clear the entry area/header.
            for (int I = 0; I < Dir.DirBlocks.Count; I++)
            {
                int Block = Dir.DirBlocks[I];
                if ((Block < 2) || (Block >= TotalBlocks))
                    return false;
                int Offset = Block * SosFormat.BlockSize;
                SosFormat.WriteU16(Logical, Offset, (I == 0) ? 0 : Dir.DirBlocks[I - 1]);
                SosFormat.WriteU16(Logical, Offset + 2,
                    (I + 1 < Dir.DirBlocks.Count) ? Dir.DirBlocks[I + 1] : 0);
                Array.Clear(Logical, Offset + 4, SosFormat.BlockSize - 4);
            }

            WriteDirectoryHeader(Dir, IsRoot, Logical, TotalBlocks, Epb, VolumeDate);

            for (int Index = 0; Index < Dir.Children.Count; Index++)
            {
                int BlockIndex;
                int Slot;
                if (Index < Epb - 1)
                {
                    BlockIndex = 0;
                    Slot = Index + 1;
                }
                else
                {
                    int Rem = Index - (Epb - 1);
                    BlockIndex = 1 + Rem / Epb;
                    Slot = Rem % Epb;
                }
                if (BlockIndex >= Dir.DirBlocks.Count)
                    return false;

                var Child = Dir.Children[Index];
                int Block = Dir.DirBlocks[BlockIndex];
                Child.EntryBlock = Block;
                Child.EntrySlot = Slot;
                int EntryOffset = Block * SosFormat.BlockSize + 4 + Slot * El;
                WriteEntry(Logical, EntryOffset, Child, Dir.KeyBlock, El);
            }

            foreach (var Child in Dir.Children)
            {
                if (Child.IsDirectory)
                {
                    if (!WriteDirectory(Child, false, Logical, TotalBlocks, Epb, VolumeDate))
                        return false;
                }
            }
            return true;
        }

        private void WriteDirectoryHeader(EntryNode Dir, bool IsRoot, byte[] Logical,
            int TotalBlocks, int Epb, uint VolumeDate)
        {
            int Block = Dir.DirBlocks[0];
            int Header = Block * SosFormat.BlockSize + 4;
            int El = SosFormat.EntryLength;
            int N = Dir.Name.Length;

            byte TypeLen = (byte)(((IsRoot ? SosFormat.StorageVolumeHeader
                : SosFormat.StorageDirectoryHeader) << 4) | N);
            Logical[Header] = TypeLen;
            for (int I = 0; I < SosFormat.MaxNameLength; I++)
                Logical[Header + 1 + I] = (byte)((I < N) ? Dir.Name[I] : 0);

            if (IsRoot)
            {
                Logical[Header + 0x10] = 0x75; // SOS/ProDOS volume marker
                SosFormat.WriteU32(Logical, Header + 0x12, 0); // modification date (unused by SOS)
                SosFormat.WriteU16(Logical, Header + 0x16, 0); // lower-case flags
                SosFormat.WriteU32(Logical, Header + 0x18, VolumeDate);
                Logical[Header + 0x1C] = 0; // version
                Logical[Header + 0x1D] = 0; // min_version
                Logical[Header + 0x1E] = 0xC3; // access: destroy/rename/write/read
                Logical[Header + 0x1F] = (byte)El;
                Logical[Header + 0x20] = (byte)Epb;
                SosFormat.WriteU16(Logical, Header + 0x21, Dir.Children.Count);
                SosFormat.WriteU16(Logical, Header + 0x23, SosFormat.BitmapBlock);
                SosFormat.WriteU16(Logical, Header + 0x25, TotalBlocks);
            }
            else
            {
                Logical[Header + 0x10] = 0x76; // ProDOS/SOS subdirectory marker
                uint Created = EncodeNodeDate(Dir, 0);
                if (Created == 0)
                    Created = VolumeDate;
                SosFormat.WriteU32(Logical, Header + 0x18, Created);
                Logical[Header + 0x1C] = 0; // version
                Logical[Header + 0x1D] = 0; // min_version
                Logical[Header + 0x1E] = 0x00; // header access (unused, real SOS disks use 0)
                Logical[Header + 0x1F] = (byte)El;
                Logical[Header + 0x20] = (byte)Epb;
                SosFormat.WriteU16(Logical, Header + 0x21, Dir.Children.Count);
                SosFormat.WriteU16(Logical, Header + 0x23, Dir.EntryBlock);
                Logical[Header + 0x25] = (byte)(Dir.EntrySlot + 1);
                Logical[Header + 0x26] = (byte)El;
            }
        }

        private void WriteEntry(byte[] Logical, int Offset, EntryNode Child,
            uint HeaderPointer, int El)
        {
            int N = Child.Name.Length;
            int Storage = Child.IsDirectory ? SosFormat.StorageDirectory : Child.StorageType;
            Logical[Offset] = (byte)((Storage << 4) | N);
            for (int I = 0; I < SosFormat.MaxNameLength; I++)
                Logical[Offset + 1 + I] = (byte)((I < N) ? Child.Name[I] : 0);

            if (Child.IsDirectory)
            {
                Logical[Offset + 16] = SosFormat.FileTypeDirectory;
                SosFormat.WriteU16(Logical, Offset + 17, (int)Child.KeyBlock);
                SosFormat.WriteU16(Logical, Offset + 19, Child.DirBlocks.Count);
                SosFormat.WriteU24(Logical, Offset + 21, (uint)(Child.DirBlocks.Count * SosFormat.BlockSize));
            }
            else
            {
                Logical[Offset + 16] = (byte)Child.FileType;
                SosFormat.WriteU16(Logical, Offset + 17, (int)Child.KeyBlock);
                SosFormat.WriteU16(Logical, Offset + 19, (int)Child.BlocksUsed);
                SosFormat.WriteU24(Logical, Offset + 21, Child.Size);
            }

            uint Created = EncodeNodeDate(Child, 0);
            uint Modified = EncodeNodeDate(Child, 1);
            if ((Created == 0) && (Modified != 0))
                Created = Modified;
            if ((Modified == 0) && (Created != 0))
                Modified = Created;
            SosFormat.WriteU32(Logical, Offset + 24, Created);
            Logical[Offset + 28] = 0; // version
            Logical[Offset + 29] = 0; // min_version
            Logical[Offset + 30] = (byte)GetAccess(Child);
            SosFormat.WriteU16(Logical, Offset + 31, Child.AuxType);
            SosFormat.WriteU32(Logical, Offset + 33, Modified);
            SosFormat.WriteU16(Logical, Offset + 37, (int)HeaderPointer);
        }

        private static int GetAccess(EntryNode Node)
        {
            bool Writable;
            if (Node.IsDirectory)
                Writable = (Node.Mode & 0x92) != 0 || Node.Mode == 0;
            else
                Writable = (Node.Mode & 0x92) != 0;
            return Writable ? 0xC3 : 0x01;
        }

        private static uint EncodeNodeDate(EntryNode Node, int Which)
        {
            return (Which == 0) ? SosFormat.EncodeTimestamp(Node.Created)
                                : SosFormat.EncodeTimestamp(Node.Modified);
        }

        private static uint LatestTimestamp(EntryNode Root)
        {
            uint Latest = 0;
            DateTime LatestDate = DateTime.MinValue;
            CollectLatest(Root, ref Latest, ref LatestDate);
            return Latest;
        }

        private static void CollectLatest(EntryNode Node, ref uint Latest, ref DateTime LatestDate)
        {
            foreach (var Child in Node.Children)
            {
                foreach (DateTime Value in new[] { Child.Created, Child.Modified })
                {
                    uint Encoded = SosFormat.EncodeTimestamp(Value);
                    if ((Encoded != 0) && (Value > LatestDate))
                    {
                        LatestDate = Value;
                        Latest = Encoded;
                    }
                }
                if (Child.IsDirectory)
                    CollectLatest(Child, ref Latest, ref LatestDate);
            }
        }

        private static bool IsKnownTypeOption(string Value)
        {
            switch (Value)
            {
                case "auto":
                case "typeless":
                case "text":
                case "ptext":
                case "code":
                case "pdata":
                case "binary":
                case "font":
                case "screen":
                case "basic":
                case "basic-data":
                case "word":
                case "system":
                case "rps-data":
                case "rps-index":
                    return true;
                default:
                    return false;
            }
        }

        private static int ResolveFileType(string Name, string Option)
        {
            switch (Option)
            {
                case "typeless": return 0x00;
                case "text": return 0x04;
                case "ptext": return 0x03;
                case "code": return 0x02;
                case "pdata": return 0x05;
                case "binary": return 0x06;
                case "font": return 0x07;
                case "screen": return 0x08;
                case "basic": return 0x09;
                case "basic-data": return 0x0A;
                case "word": return 0x0B;
                case "system": return 0x0C;
                case "rps-data": return 0x10;
                case "rps-index": return 0x11;
                case "auto": break;
                default: return -1;
            }

            switch (System.IO.Path.GetExtension(Name).ToUpperInvariant())
            {
                case ".TEXT":
                case ".TXT":
                case ".DOC":
                    return 0x04;
                case ".PCD":
                case ".CODE":
                    return 0x02;
                case ".PDA":
                case ".DATA":
                    return 0x05;
                case ".BIN":
                    return 0x06;
                case ".SYS":
                case ".KERNEL":
                case ".DRIVER":
                case ".INTERP":
                    return 0x0C;
                case ".FONT":
                    return 0x07;
                case ".PIC":
                case ".PICT":
                case ".GRAF":
                case ".FOTO":
                case ".INV":
                    return 0x08;
                case ".BAS":
                    return 0x09;
                case ".RPS":
                    return 0x10;
                case ".RPI":
                    return 0x11;
                case ".WORD":
                    return 0x0B;
                default:
                    return 0x06;
            }
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;
    }
}
