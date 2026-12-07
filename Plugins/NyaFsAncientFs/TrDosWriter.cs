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
    /// Builds a fresh TR-DOS image (ZX Spectrum .trd): 256-byte sectors, 16
    /// sectors per track.  Track 0 holds the 128-entry catalogue (sectors 0..7)
    /// and the disk information sector (sector 8); file data starts at track 1.
    /// </summary>
    public sealed class TrDosWriter : Writer
    {
        private const int SectorSize = 256;
        private const int SectorsPerTrack = 16;
        private const int CatalogueSize = 2048;
        private const int EntrySize = 16;
        private const int MaxEntries = 128;
        private const int DiskInfoOffset = 0x800;
        private const int MaxFileSectors = 255;

        private sealed class Entry
        {
            public string BaseName;
            public byte Extension;
            public int FirstParameter;
            public int SecondParameter;
            public byte[] Content;
            public int Sectors;
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            string DefaultExtension = Fs.GetFilesystemOption("trdos", "ext", "B") ?? "B";
            if (!IsExtension(DefaultExtension))
                return false;

            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Fs.Fs.Root.Items)
            {
                if ((Item.ItemType != FilesystemItemType.File) &&
                    (Item.ItemType != FilesystemItemType.SymLink))
                    return false;

                if (!TrySplitName(Item.ShortFilename, DefaultExtension, out string Base, out byte Ext))
                    return false;
                if (!Names.Add(Base + "." + (char)Ext))
                    return false;

                byte[] Content = GetContent(Item);
                if (Content.Length > MaxFileSectors * SectorSize)
                    return false;
            }

            return Fs.Fs.Root.Items.Count <= MaxEntries;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "TR-DOS supports a flat directory, names of up to 8 characters plus a one-character extension");

            int Type = GetDiskType(Fs);
            int TotalSectors = TotalSectorsFor(Type);
            string Label = Fs.GetFilesystemOption("trdos", "label", "NYAFS") ?? "";
            if (Label.Length > 8)
                throw new InvalidOperationException("TR-DOS label is limited to 8 characters");
            string DefaultExtension = Fs.GetFilesystemOption("trdos", "ext", "B") ?? "B";
            if (!IsExtension(DefaultExtension))
                throw new InvalidOperationException("TR-DOS default extension must be one printable character");
            int Address = GetIntOption(Fs, "address", 0x8000);
            if ((Address < 0) || (Address > 0xFFFF))
                throw new InvalidOperationException("TR-DOS start address must be 0..65535");

            var Entries = new List<Entry>();
            foreach (var Item in Fs.Fs.Root.Items)
            {
                if (!TrySplitName(Item.ShortFilename, DefaultExtension, out string Base, out byte Ext))
                    throw new InvalidOperationException("Invalid TR-DOS file name: " + Item.ShortFilename);

                byte[] Content = GetContent(Item);
                int Sectors = (Content.Length + SectorSize - 1) / SectorSize;
                if (((char)Ext == '#') && (Sectors < 16))
                    Sectors = 16; // print files use a 4096-byte buffer

                Entries.Add(new Entry
                {
                    BaseName = Base,
                    Extension = Ext,
                    Content = Content,
                    Sectors = Sectors
                });
            }

            FsData = new byte[(long)TotalSectors * SectorSize];

            int Cursor = SectorsPerTrack;
            foreach (var Entry in Entries)
            {
                if (Entry.Sectors > MaxFileSectors)
                    throw new InvalidOperationException(
                        "TR-DOS file is limited to 255 sectors: " + Entry.BaseName);

                SetParameters(Entry, Address);

                if (Entry.Sectors == 0)
                    continue;
                if (Cursor + Entry.Sectors > TotalSectors)
                    throw new InvalidOperationException("TR-DOS image is full");

                Array.Copy(Entry.Content, 0, FsData, (long)Cursor * SectorSize, Entry.Content.Length);
                Cursor += Entry.Sectors;
            }

            WriteCatalogue(Entries, Cursor, Type, Label, TotalSectors);
        }

        private static byte[] GetContent(FilesystemItem Item)
        {
            if (Item is File File)
                return File.Content ?? Array.Empty<byte>();
            if (Item is SymLink Link)
                return Encoding.ASCII.GetBytes(Link.Target ?? "");
            throw new InvalidOperationException("Unsupported TR-DOS item: " + Item.ItemType);
        }

        private static void SetParameters(Entry Entry, int Address)
        {
            switch ((char)Entry.Extension)
            {
                case 'B':
                    Entry.FirstParameter = Entry.Content.Length;
                    Entry.SecondParameter = Entry.Content.Length;
                    break;
                case 'D':
                case '#':
                    Entry.FirstParameter = 0;
                    Entry.SecondParameter = Entry.Content.Length;
                    break;
                default:
                    Entry.FirstParameter = Address;
                    Entry.SecondParameter = Entry.Content.Length;
                    break;
            }
        }

        private void WriteCatalogue(List<Entry> Entries, int Cursor, int Type, string Label,
            int TotalSectors)
        {
            int DataStart = SectorsPerTrack;
            int Used = 0;

            for (int I = 0; I < Entries.Count; I++)
            {
                var Entry = Entries[I];
                int Offset = I * EntrySize;
                var Name = Encoding.ASCII.GetBytes(Entry.BaseName);

                for (int C = 0; C < 8; C++)
                    FsData[Offset + C] = (C < Name.Length) ? Name[C] : (byte)0x20;
                FsData[Offset + 8] = Entry.Extension;
                FsData[Offset + 9] = (byte)(Entry.FirstParameter & 0xFF);
                FsData[Offset + 10] = (byte)((Entry.FirstParameter >> 8) & 0xFF);
                FsData[Offset + 11] = (byte)(Entry.SecondParameter & 0xFF);
                FsData[Offset + 12] = (byte)((Entry.SecondParameter >> 8) & 0xFF);
                FsData[Offset + 13] = (byte)Entry.Sectors;

                int Start = DataStart + Used;
                if (Entry.Sectors == 0)
                {
                    FsData[Offset + 14] = 0;
                    FsData[Offset + 15] = 0;
                }
                else
                {
                    FsData[Offset + 14] = (byte)(Start % SectorsPerTrack);
                    FsData[Offset + 15] = (byte)(Start / SectorsPerTrack);
                }

                Used += Entry.Sectors;
            }

            int Info = DiskInfoOffset;
            bool Full = Cursor >= TotalSectors;
            FsData[Info + 225] = Full ? (byte)0 : (byte)(Cursor % SectorsPerTrack);
            FsData[Info + 226] = Full ? (byte)0 : (byte)(Cursor / SectorsPerTrack);
            FsData[Info + 227] = (byte)Type;
            FsData[Info + 228] = (byte)Entries.Count;
            int Free = TotalSectors - Cursor;
            FsData[Info + 229] = (byte)(Free & 0xFF);
            FsData[Info + 230] = (byte)((Free >> 8) & 0xFF);
            FsData[Info + 231] = 0x10;
            FsData[Info + 244] = 0;
            for (int I = 0; I < 8; I++)
                FsData[Info + 245 + I] = (I < Label.Length) ? (byte)Label[I] : (byte)0x20;
        }

        private static int GetDiskType(LinuxFilesystem Fs)
        {
            string Text = Fs.GetFilesystemOption("trdos", "type", null);
            if (!String.IsNullOrEmpty(Text))
            {
                if (!int.TryParse(Text, out int Value) || (Value < 22) || (Value > 25))
                    throw new InvalidOperationException("TR-DOS disk type must be 22, 23, 24 or 25");
                return Value;
            }

            switch (Fs.FsSize)
            {
                case 655360: return 22;
                case 327680: return 23;
                case 163840: return 25;
                default: return 22;
            }
        }

        private static int TotalSectorsFor(int Type)
        {
            switch (Type)
            {
                case 22: return 80 * 2 * SectorsPerTrack;
                case 23: return 40 * 2 * SectorsPerTrack;
                case 24: return 80 * 1 * SectorsPerTrack;
                case 25: return 40 * 1 * SectorsPerTrack;
                default: throw new InvalidOperationException("Invalid TR-DOS disk type");
            }
        }

        private static int GetIntOption(LinuxFilesystem Fs, string Name, int Default)
        {
            string Text = Fs.GetFilesystemOption("trdos", Name, null);
            if (String.IsNullOrEmpty(Text))
                return Default;
            if (!int.TryParse(Text, out int Value))
                throw new InvalidOperationException("Invalid TR-DOS option " + Name + ": " + Text);
            return Value;
        }

        private static bool TrySplitName(string Name, string DefaultExtension, out string Base, out byte Ext)
        {
            Base = null;
            Ext = 0;
            if (String.IsNullOrEmpty(Name) || (Name.Length > 10))
                return false;

            int Dot = Name.LastIndexOf('.');
            if (Dot >= 0)
            {
                if (Dot == 0)
                    return false;
                Base = Name.Substring(0, Dot);
                if (Name.Length != Dot + 2)
                    return false;
                Ext = (byte)Name[Dot + 1];
            }
            else
            {
                Base = Name;
                Ext = (byte)DefaultExtension[0];
            }

            if ((Base.Length < 1) || (Base.Length > 8))
                return false;
            if ((Ext < 0x21) || (Ext > 0x7E))
                return false;
            if ((Base[0] == ' ') || (Base[Base.Length - 1] == ' '))
                return false;

            foreach (char C in Base)
                if ((C < 0x20) || (C > 0x7E) || (C == '/') || (C == '\\'))
                    return false;
            return true;
        }

        private static bool IsExtension(string Text) =>
            (Text != null) && (Text.Length == 1) && (Text[0] >= 0x21) && (Text[0] <= 0x7E);
    }
}
