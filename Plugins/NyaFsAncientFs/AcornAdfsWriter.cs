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
    /// Builds a fresh Acorn ADFS (FileCore old-map / "Hugo") disc image:
    ///   format s = 640 sectors (160 KiB, 40-track single sided ADF),
    ///   format m = 1280 sectors (320 KiB, 80-track single sided ADF),
    ///   format l = 2560 sectors (640 KiB, 80-track double sided track-interleaved ADL).
    /// Supports nested directories (5-sector directory blocks, 47 entries each),
    /// files with load/exec/access metadata (preserved via adfs.* xattrs when
    /// present) and a single free-space-map block.
    /// </summary>
    public sealed class AcornAdfsWriter : Writer
    {
        private const int SectorSize = AcornAdfsReader.SectorSize;
        private const int SectorsPerTrack = AcornAdfsReader.SectorsPerTrack;
        private const int DirectorySectors = AcornAdfsReader.DirectorySectors;
        private const int DirectorySize = AcornAdfsReader.DirectorySize;
        private const int RootSector = AcornAdfsReader.RootSector;
        private const int MaxEntries = AcornAdfsReader.MaxEntries;

        private sealed class Entry
        {
            public string Name;
            public bool IsDirectory;
            public uint Mode;
            public byte Access;
            public uint Load;
            public uint Exec;
            public byte[] Content;
            public int StartSector;
            public readonly List<Entry> Children = new List<Entry>();
        }

        private byte[] FsData;
        private bool IsAdl;
        private int TotalSectors;
        private byte[] Image;
        private int NextFree;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private static bool IsValidName(string Name)
        {
            if (String.IsNullOrEmpty(Name) || (Name.Length > 10))
                return false;
            foreach (char Ch in Name)
                if ((Ch < 0x21) || (Ch > 0x7E))
                    return false;
            return true;
        }

        private static string ShortName(string Filename)
        {
            if (String.IsNullOrEmpty(Filename))
                return "";
            int Pos = Filename.LastIndexOf('/');
            return (Pos >= 0) ? Filename.Substring(Pos + 1) : Filename;
        }

        private static uint ReadLe32(byte[] Value, uint Default)
        {
            if ((Value == null) || (Value.Length < 4))
                return Default;
            return (uint)(Value[0] | (Value[1] << 8) | (Value[2] << 16) | (Value[3] << 24));
        }

        private static byte DeriveFileAccess(uint Mode)
        {
            bool Writable = (Mode & 0x92) != 0; // any write permission (octal 0222)
            byte Access = 0;
            if ((Mode & 0x100) != 0) Access |= 0x01; // owner R (0400)
            if ((Mode & 0x80) != 0) Access |= 0x02;  // owner W (0200)
            if ((Mode & 0x40) != 0) Access |= 0x10;  // owner E (0100)
            if ((Mode & 0x24) != 0) Access |= 0x20;  // public R (0044)
            if ((Mode & 0x12) != 0) Access |= 0x40;  // public W (0022)
            if ((Mode & 0x09) != 0) Access |= 0x80;  // public E (0011)
            if (!Writable)
                Access |= 0x04; // L (locked / read-only)
            if ((Access & 0x60) == 0)
                Access |= 0x01;
            return Access;
        }

        private static Entry CollectDir(Dir Dir, string Path, bool Root)
        {
            var Result = new Entry
            {
                Name = Root ? "$" : ShortName(Dir.ShortFilename),
                IsDirectory = true,
                Mode = (uint)(Dir.Mode & 0xFFF)
            };
            if (!Root && !IsValidName(Result.Name))
                throw new InvalidOperationException("Invalid ADFS directory name: " + Result.Name);

            if (Dir.Xattrs != null && Dir.Xattrs.TryGetValue("adfs.access", out byte[] RawAccess) &&
                (RawAccess != null) && (RawAccess.Length >= 1))
                Result.Access = (byte)(RawAccess[0] | 0x08);
            else
                Result.Access = 0x08 | 0x04 | 0x01; // D | L | R (DLR, as *CDIR)

            var UpperNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var Item in Dir.Items)
            {
                string Name = ShortName(Item.Filename);
                if (!IsValidName(Name))
                    throw new InvalidOperationException("Invalid ADFS name: " + Item.Filename);
                if (!UpperNames.Add(Name))
                    throw new InvalidOperationException("Duplicate ADFS name: " + Name);

                if (Item.ItemType == FilesystemItemType.Directory)
                {
                    var Sub = CollectDir((Dir)Item, Path.Length == 0 ? Name : Path + "/" + Name, false);
                    Result.Children.Add(Sub);
                    continue;
                }

                byte[] Content;
                if (Item is File File)
                    Content = File.Content ?? Array.Empty<byte>();
                else if (Item is SymLink Link)
                    Content = Encoding.ASCII.GetBytes(Link.Target ?? "");
                else
                    throw new InvalidOperationException("Unsupported ADFS item type: " + Item.ItemType);

                var FileEntry = new Entry
                {
                    Name = Name,
                    IsDirectory = false,
                    Mode = (uint)(Item.Mode & 0xFFF),
                    Content = Content,
                    Load = 0,
                    Exec = 0
                };
                if (Item.Xattrs != null)
                {
                    FileEntry.Load = ReadLe32(Item.Xattrs.TryGetValue("adfs.load", out byte[] L) ? L : null, 0);
                    FileEntry.Exec = ReadLe32(Item.Xattrs.TryGetValue("adfs.exec", out byte[] E) ? E : null, 0);
                    if (Item.Xattrs.TryGetValue("adfs.access", out byte[] A) && (A != null) && (A.Length >= 1))
                        FileEntry.Access = (byte)(A[0] & ~0x08);
                    else
                        FileEntry.Access = DeriveFileAccess(FileEntry.Mode);
                }
                else
                    FileEntry.Access = DeriveFileAccess(FileEntry.Mode);
                Result.Children.Add(FileEntry);
            }

            Result.Children.Sort((A, B) => String.Compare(A.Name, B.Name, StringComparison.OrdinalIgnoreCase));
            if (Result.Children.Count > MaxEntries)
                throw new InvalidOperationException("ADFS directory has more than 47 entries");
            return Result;
        }

        private static bool TryGetFormat(LinuxFilesystem Fs, out int Sectors, out bool Adl)
        {
            Sectors = 0;
            Adl = false;
            long Size = Fs.FsSize;
            if (Size > 0)
            {
                if (Size == 640L * SectorSize) { Sectors = 640; Adl = false; return true; }
                if (Size == 1280L * SectorSize) { Sectors = 1280; Adl = false; return true; }
                if (Size == 2560L * SectorSize) { Sectors = 2560; Adl = true; return true; }
                return false;
            }
            string Format = (Fs.GetFilesystemOption("adfs", "format", "m") ?? "m").ToLowerInvariant();
            switch (Format)
            {
                case "s": Sectors = 640; Adl = false; return true;
                case "m": Sectors = 1280; Adl = false; return true;
                case "l": Sectors = 2560; Adl = true; return true;
                default: return false;
            }
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            try
            {
                if (!TryGetFormat(Fs, out _, out _))
                    return false;
                string Title = Fs.GetFilesystemOption("adfs", "title", "NYAFS") ?? "";
                if ((Title.Length > 19) || !IsAsciiTitle(Title))
                    return false;
                CollectDir(Fs.Fs.Root, "", true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsAsciiTitle(string Title)
        {
            foreach (char Ch in Title)
                if ((Ch < 0x20) || (Ch > 0x7E))
                    return false;
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException("Acorn ADFS writer cannot build the image (names, title, types or size are invalid)");
            if (!TryGetFormat(Fs, out TotalSectors, out IsAdl))
                throw new InvalidOperationException("Unsupported ADFS image size");
            string Title = Fs.GetFilesystemOption("adfs", "title", "NYAFS") ?? "NYAFS";

            var Root = CollectDir(Fs.Fs.Root, "", true);
            Root.StartSector = RootSector;
            Image = new byte[TotalSectors * SectorSize];
            NextFree = RootSector + DirectorySectors;

            Layout(Root);
            WriteDirectoryBlock(Root, RootSector, Title);
            WriteFreeSpaceMap();
            FsData = Image;
        }

        private void Layout(Entry Dir)
        {
            foreach (var Child in Dir.Children)
            {
                if (Child.IsDirectory)
                {
                    if (NextFree + DirectorySectors > TotalSectors)
                        throw new InvalidOperationException("Acorn ADFS disc is full");
                    Child.StartSector = NextFree;
                    NextFree += DirectorySectors;
                    Layout(Child);
                    WriteDirectoryBlock(Child, Dir.StartSector, Child.Name);
                }
                else
                {
                    int Needed = (Child.Content.Length + SectorSize - 1) / SectorSize;
                    if (Needed == 0)
                    {
                        Child.StartSector = 0;
                        continue;
                    }
                    if (NextFree + Needed > TotalSectors)
                        throw new InvalidOperationException("Acorn ADFS disc is full");
                    Child.StartSector = NextFree;
                    NextFree += Needed;
                    for (int I = 0; I < Needed; I++)
                    {
                        var Sector = new byte[SectorSize];
                        int Offset = I * SectorSize;
                        int Count = Math.Min(SectorSize, Child.Content.Length - Offset);
                        if (Count > 0)
                            Buffer.BlockCopy(Child.Content, Offset, Sector, 0, Count);
                        WriteSector(Child.StartSector + I, Sector);
                    }
                }
            }
        }

        private void WriteDirectoryBlock(Entry Dir, int ParentSector, string Title)
        {
            var Block = new byte[DirectorySize];
            Block[0] = 0x01;
            Block[1] = (byte)'H';
            Block[2] = (byte)'u';
            Block[3] = (byte)'g';
            Block[4] = (byte)'o';

            int Offset = 5;
            foreach (var Child in Dir.Children)
            {
                var NameField = new byte[10];
                var NameBytes = Encoding.ASCII.GetBytes(Child.Name);
                for (int I = 0; I < 10; I++)
                    NameField[I] = (byte)((I < NameBytes.Length) ? NameBytes[I] : 0x0D);
                for (int I = 0; I < 10; I++)
                    if ((Child.Access & (1 << I)) != 0)
                        NameField[I] |= 0x80;
                Buffer.BlockCopy(NameField, 0, Block, Offset, 10);
                Write32Le(Block, Offset + 0x0A, Child.Load);
                Write32Le(Block, Offset + 0x0E, Child.Exec);
                Write32Le(Block, Offset + 0x12, Child.IsDirectory ? (uint)DirectorySize : (uint)Child.Content.Length);
                Write24Le(Block, Offset + 0x16, Child.StartSector);
                Block[Offset + 0x19] = 0;
                Offset += AcornAdfsReader.EntrySize;
            }
            if (Offset < 0x4CB)
                Block[Offset] = 0;

            WriteString(Block, 0x4CC, 10, Dir.Name);
            Write24Le(Block, 0x4D6, ParentSector);
            WriteString(Block, 0x4D9, 19, Title ?? Dir.Name);
            Block[0x4FA] = 0x01;
            Block[0x4FB] = (byte)'H';
            Block[0x4FC] = (byte)'u';
            Block[0x4FD] = (byte)'g';
            Block[0x4FE] = (byte)'o';

            for (int I = 0; I < DirectorySectors; I++)
            {
                var Sector = new byte[SectorSize];
                Buffer.BlockCopy(Block, I * SectorSize, Sector, 0, SectorSize);
                WriteSector(Dir.StartSector + I, Sector);
            }
        }

        private void WriteFreeSpaceMap()
        {
            var S0 = new byte[SectorSize];
            var S1 = new byte[SectorSize];
            int ListEnd = 0;
            if (NextFree < TotalSectors)
            {
                Write24Le(S0, 0, NextFree);
                Write24Le(S1, 0, TotalSectors - NextFree);
                ListEnd = 3;
            }
            Write24Le(S0, 0xFC, TotalSectors);
            S1[0xFB] = 0;
            S1[0xFC] = 0;
            S1[0xFD] = 0;
            S1[0xFE] = (byte)ListEnd;
            S0[0xFF] = Checksum(S0);
            S1[0xFF] = Checksum(S1);
            WriteSector(0, S0);
            WriteSector(1, S1);
        }

        private static byte Checksum(byte[] Sector)
        {
            int Total = 255;
            for (int I = 254; I >= 0; I--)
            {
                if (Total > 255)
                    Total = (Total + 1) & 0xFF;
                Total += Sector[I];
            }
            return (byte)(Total & 0xFF);
        }

        private int SectorOffset(int LogicalSector)
        {
            if (!IsAdl)
                return LogicalSector * SectorSize;
            int Half = TotalSectors / 2;
            int FileSector;
            if (LogicalSector < Half)
            {
                int Track = LogicalSector / SectorsPerTrack;
                int Sec = LogicalSector % SectorsPerTrack;
                FileSector = Track * 2 * SectorsPerTrack + Sec;
            }
            else
            {
                int Logical = LogicalSector - Half;
                int Track = Logical / SectorsPerTrack;
                int Sec = Logical % SectorsPerTrack;
                FileSector = Track * 2 * SectorsPerTrack + SectorsPerTrack + Sec;
            }
            return FileSector * SectorSize;
        }

        private void WriteSector(int LogicalSector, byte[] Sector)
        {
            int Offset = SectorOffset(LogicalSector);
            if ((Offset < 0) || (Offset + SectorSize > Image.Length))
                throw new InvalidOperationException("ADFS sector outside image");
            Buffer.BlockCopy(Sector, 0, Image, Offset, SectorSize);
        }

        private static void WriteString(byte[] Buffer, int Offset, int Length, string Text)
        {
            var Bytes = Encoding.ASCII.GetBytes(Text ?? "");
            for (int I = 0; I < Length; I++)
                Buffer[Offset + I] = (byte)((I < Bytes.Length) ? Bytes[I] : 0x0D);
        }

        private static void Write24Le(byte[] Buffer, int Offset, int Value)
        {
            Buffer[Offset] = (byte)(Value & 0xFF);
            Buffer[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            Buffer[Offset + 2] = (byte)((Value >> 16) & 0xFF);
        }

        private static void Write32Le(byte[] Buffer, int Offset, uint Value)
        {
            Buffer[Offset] = (byte)(Value & 0xFF);
            Buffer[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            Buffer[Offset + 2] = (byte)((Value >> 16) & 0xFF);
            Buffer[Offset + 3] = (byte)((Value >> 24) & 0xFF);
        }
    }
}
