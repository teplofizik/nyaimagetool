using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh Apple Pascal (UCSD p-System) volume.  The flat root
    /// directory spans blocks 2-5 (one volume header plus up to 77 entries)
    /// and file contents are allocated contiguously from block 6.  The image
    /// can be emitted in DOS 3.3 sector order (.dsk/.do, default) or ProDOS
    /// block order (.po).
    /// </summary>
    public sealed class PascalWriter : Writer
    {
        private sealed class Entry
        {
            public string Name;
            public byte[] Content;
            public int Type;
            public DateTime Modified;
            public ushort StartBlock;
            public int BlockCount;
            public ushort LastByte;
        }

        private readonly long VolumeBytes;
        private readonly string VolumeName;
        private readonly bool ProDosOrder;
        private readonly string TypeOption;
        private readonly bool ConfigValid;

        private byte[] FsData;

        public PascalWriter(long VolumeBytes, string VolumeName = "PASCAL",
            bool ProDosOrder = false, string FileType = "auto")
        {
            this.VolumeBytes = VolumeBytes;
            this.VolumeName = NormalizeVolumeName(VolumeName);
            this.ProDosOrder = ProDosOrder;
            this.TypeOption = (FileType ?? "auto").Trim().ToLowerInvariant();

            long Blocks = VolumeBytes / PascalFormat.BlockSize;
            ConfigValid = (VolumeBytes >= PascalFormat.FirstDataBlock * PascalFormat.BlockSize) &&
                ((VolumeBytes % PascalFormat.BlockSize) == 0) &&
                (Blocks <= PascalFormat.MaxBlocks) &&
                (this.VolumeName != null) &&
                IsKnownTypeOption(this.TypeOption);
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        /// <summary>
        /// Volume size: explicit pascal.blocks option, otherwise FsSize when
        /// set and valid, otherwise the standard 280-block (140 KiB) disk.
        /// Returns zero for an explicitly invalid size.
        /// </summary>
        public static long ImageSize(LinuxFilesystem Fs)
        {
            string Text = Fs?.GetFilesystemOption("pascal", "blocks", null);
            if (!String.IsNullOrEmpty(Text))
            {
                if (!Int32.TryParse(Text, out int Blocks) ||
                    (Blocks < PascalFormat.FirstDataBlock) || (Blocks > PascalFormat.MaxBlocks))
                    return 0;
                return (long)Blocks * PascalFormat.BlockSize;
            }

            if ((Fs != null) && (Fs.FsSize > 0))
            {
                if ((Fs.FsSize % PascalFormat.BlockSize) != 0)
                    return 0;
                long Blocks = Fs.FsSize / PascalFormat.BlockSize;
                if ((Blocks < PascalFormat.FirstDataBlock) || (Blocks > PascalFormat.MaxBlocks))
                    return 0;
                return Fs.FsSize;
            }

            return 280L * PascalFormat.BlockSize;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if (!ConfigValid || (Fs == null) || (Fs.Fs?.Root == null))
                return false;
            return TryCollect(Fs, out _);
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryCollect(Fs, out var Entries))
                throw new InvalidOperationException(
                    "Apple Pascal supports a flat root with 1..77 non-empty files, " +
                    "names of 1..15 printable ASCII characters and enough volume blocks");

            int TotalBlocks = (int)(VolumeBytes / PascalFormat.BlockSize);
            var Directory = new byte[PascalFormat.DirectoryBytes];

            // Volume header entry.
            PascalFormat.WriteU16(Directory, 0, 0);
            PascalFormat.WriteU16(Directory, 2, PascalFormat.FirstDataBlock);
            PascalFormat.WriteU16(Directory, 4, 0);
            Directory[6] = (byte)VolumeName.Length;
            for (int I = 0; I < PascalFormat.MaxVolumeNameLength; I++)
                Directory[7 + I] = (byte)((I < VolumeName.Length) ? VolumeName[I] : 0);
            PascalFormat.WriteU16(Directory, 0x0E, TotalBlocks);
            PascalFormat.WriteU16(Directory, 0x10, Entries.Count);
            PascalFormat.WriteU16(Directory, 0x12, 0);
            PascalFormat.WriteU16(Directory, 0x14,
                PascalFormat.EncodeTimestamp(LatestTimestamp(Entries)));

            var Logical = new byte[(long)TotalBlocks * PascalFormat.BlockSize];

            for (int I = 0; I < Entries.Count; I++)
            {
                var Entry = Entries[I];
                int Offset = (I + 1) * PascalFormat.EntrySize;

                PascalFormat.WriteU16(Directory, Offset, Entry.StartBlock);
                PascalFormat.WriteU16(Directory, Offset + 2,
                    Entry.StartBlock + Entry.BlockCount);
                PascalFormat.WriteU16(Directory, Offset + 4, Entry.Type);

                Directory[Offset + 6] = (byte)Entry.Name.Length;
                for (int C = 0; C < PascalFormat.MaxNameLength; C++)
                    Directory[Offset + 7 + C] = (byte)((C < Entry.Name.Length) ? Entry.Name[C] : 0);
                PascalFormat.WriteU16(Directory, Offset + 0x16, Entry.LastByte);
                PascalFormat.WriteU16(Directory, Offset + 0x18,
                    PascalFormat.EncodeTimestamp(Entry.Modified));

                for (int BlockIndex = 0; BlockIndex < Entry.BlockCount; BlockIndex++)
                {
                    int SourceOffset = BlockIndex * PascalFormat.BlockSize;
                    int Copy = Math.Min(PascalFormat.BlockSize, Entry.Content.Length - SourceOffset);
                    long Target = ((long)Entry.StartBlock + BlockIndex) * PascalFormat.BlockSize;
                    Array.Copy(Entry.Content, SourceOffset, Logical, Target, Copy);
                }
            }

            Array.Copy(Directory, 0, Logical, PascalFormat.DirectoryOffset,
                PascalFormat.DirectoryBytes);

            if (ProDosOrder)
            {
                FsData = Logical;
                return;
            }

            var Image = new byte[Logical.Length];
            var Block = new byte[PascalFormat.BlockSize];
            for (int I = 0; I < TotalBlocks; I++)
            {
                Array.Copy(Logical, (long)I * PascalFormat.BlockSize, Block, 0,
                    PascalFormat.BlockSize);
                PascalFormat.WriteBlock(Image, false, I, Block);
            }
            FsData = Image;
        }

        private bool TryCollect(LinuxFilesystem Fs, out List<Entry> Entries)
        {
            Entries = new List<Entry>();
            if (!ConfigValid || (Fs == null) || (Fs.Fs?.Root == null))
                return false;

            int TotalBlocks = (int)(VolumeBytes / PascalFormat.BlockSize);
            if ((TotalBlocks < PascalFormat.FirstDataBlock) ||
                (TotalBlocks > PascalFormat.MaxBlocks))
                return false;

            var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long NextBlock = PascalFormat.FirstDataBlock;

            foreach (var Item in Fs.Fs.Root.Items)
            {
                if (Item == null)
                    return false;
                if (Item.ItemType != FilesystemItemType.File)
                    return false;
                if (Entries.Count >= PascalFormat.MaxFiles)
                    return false;

                string Name = NormalizeFileName(Item.ShortFilename);
                if (Name == null)
                    return false;
                if (!Names.Add(Name))
                    return false;

                byte[] Content = (Item as File)?.Content ?? Array.Empty<byte>();
                // Zero bytes used in the last block makes Apple Pascal delete
                // the entry at boot, so zero-length files cannot be stored.
                if (Content.Length == 0)
                    return false;

                long BlockCount = ((long)Content.Length + PascalFormat.BlockSize - 1) /
                    PascalFormat.BlockSize;
                if (BlockCount <= 0)
                    return false;
                if (NextBlock + BlockCount > TotalBlocks)
                    return false;

                int Type = ResolveFileType(Name, TypeOption);
                if (Type < 0)
                    return false;

                int Remainder = Content.Length % PascalFormat.BlockSize;
                Entries.Add(new Entry
                {
                    Name = Name,
                    Content = Content,
                    Type = Type,
                    Modified = Item.Modified,
                    StartBlock = (ushort)NextBlock,
                    BlockCount = (int)BlockCount,
                    LastByte = (ushort)((Remainder == 0) ? PascalFormat.BlockSize : Remainder)
                });
                NextBlock += BlockCount;
            }

            return true;
        }

        private static DateTime LatestTimestamp(List<Entry> Entries)
        {
            DateTime Latest = DateTime.MinValue;
            foreach (var Entry in Entries)
            {
                if ((Entry.Modified == DateTime.MinValue) ||
                    (PascalFormat.EncodeTimestamp(Entry.Modified) == 0))
                    continue;
                if ((Latest == DateTime.MinValue) || (Entry.Modified > Latest))
                    Latest = Entry.Modified;
            }
            return Latest;
        }

        private static string NormalizeVolumeName(string Name)
        {
            if (Name == null)
                return null;
            Name = Name.Trim().ToUpperInvariant();
            if (!PascalFormat.IsValidName(Name, PascalFormat.MaxVolumeNameLength))
                return null;
            return Name;
        }

        private static string NormalizeFileName(string Name)
        {
            if (Name == null)
                return null;
            Name = Name.Trim().ToUpperInvariant();
            if ((Name == ".") || (Name == "..") ||
                !PascalFormat.IsValidName(Name, PascalFormat.MaxNameLength))
                return null;
            return Name;
        }

        private static bool IsKnownTypeOption(string Value)
        {
            switch (Value)
            {
                case "auto":
                case "bad":
                case "code":
                case "text":
                case "info":
                case "data":
                case "graf":
                case "foto":
                case "securdir":
                    return true;
                default:
                    return false;
            }
        }

        private static int ResolveFileType(string Name, string Option)
        {
            switch (Option)
            {
                case "bad": return PascalFormat.TypeBad;
                case "code": return PascalFormat.TypeCode;
                case "text": return PascalFormat.TypeText;
                case "info": return PascalFormat.TypeInfo;
                case "data": return PascalFormat.TypeData;
                case "graf": return PascalFormat.TypeGraf;
                case "foto": return PascalFormat.TypeFoto;
                case "securdir": return PascalFormat.TypeSecureDir;
                case "auto": break;
                default: return -1;
            }

            switch (System.IO.Path.GetExtension(Name).ToUpperInvariant())
            {
                case ".BAD": return PascalFormat.TypeBad;
                case ".CODE": return PascalFormat.TypeCode;
                case ".TEXT": return PascalFormat.TypeText;
                case ".INFO": return PascalFormat.TypeInfo;
                case ".DATA": return PascalFormat.TypeData;
                case ".GRAF": return PascalFormat.TypeGraf;
                case ".FOTO": return PascalFormat.TypeFoto;
                default: return PascalFormat.TypeData;
            }
        }
    }
}
