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
    /// Builds a fresh Tandy Color Computer Disk BASIC (DECB) image: raw
    /// .dsk with 18 sectors of 256 bytes per track, directory track 17, a
    /// granule map in sector 2 and 32-byte directory entries in sectors 3-11.
    /// Files are granule chains (9 sectors per granule).
    /// </summary>
    public sealed class CocoDosWriter : Writer
    {
        private const int SectorSize = 256;
        private const int SectorsPerTrack = 18;
        private const int DirectoryTrack = 17;
        private const int GranuleMapSector = 2;
        private const int DirectoryFirstSector = 3;
        private const int DirectoryLastSector = 11;
        private const int SectorsPerGranule = 9;
        private const int BytesPerGranule = SectorsPerGranule * SectorSize;
        private const int EntrySize = 32;
        private const int EntriesPerSector = SectorSize / EntrySize;
        private const int MaxEntries = (DirectoryLastSector - DirectoryFirstSector + 1) * EntriesPerSector;
        private const byte Free = 0xFF;

        private sealed class Entry
        {
            public string Base;
            public string Ext;
            public byte Type;
            public byte Encoding;
            public byte[] Content;
            public readonly List<int> Granules = new List<int>();
        }

        private byte[] FsData;
        private int Tracks;
        private int GranuleMapOffset;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            var Names = new HashSet<string>(StringComparer.Ordinal);
            long NeededGranules = 0;
            foreach (var Item in Fs.Fs.Root.Items)
            {
                if ((Item.ItemType != FilesystemItemType.File) &&
                    (Item.ItemType != FilesystemItemType.SymLink))
                    return false;

                if (!TryParseName(Item.ShortFilename, out string Base, out string Ext))
                    return false;
                if (!Names.Add(Base + "." + Ext))
                    return false;

                byte[] Content = GetContent(Item);
                if (Content.Length == 0)
                    return false; // DECB has no zero-length files
                NeededGranules += (Content.Length + BytesPerGranule - 1) / BytesPerGranule;
            }

            int MaxGranules = (GetTracks(Fs) - 1) * 2;
            return (Fs.Fs.Root.Items.Count <= MaxEntries) && (NeededGranules <= MaxGranules);
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "CoCo Disk BASIC supports a flat 8.3 directory, non-empty files and up to 72 entries");

            Tracks = GetTracks(Fs);
            int MaxGranules = (Tracks - 1) * 2;
            FsData = new byte[(long)Tracks * SectorsPerTrack * SectorSize];
            for (int I = 0; I < FsData.Length; I++)
                FsData[I] = Free;

            int DirectoryOffset = DirectoryTrack * SectorsPerTrack * SectorSize;
            GranuleMapOffset = DirectoryOffset + (GranuleMapSector - 1) * SectorSize;
            var Map = new byte[MaxGranules];
            for (int I = 0; I < Map.Length; I++)
                Map[I] = Free;

            var Entries = new List<Entry>();
            foreach (var Item in Fs.Fs.Root.Items)
            {
                TryParseName(Item.ShortFilename, out string Base, out string Ext);
                byte[] Content = GetContent(Item);
                var Entry = new Entry
                {
                    Base = Base,
                    Ext = Ext,
                    Content = Content
                };
                SetType(Entry);
                Entries.Add(Entry);
            }

            int NextFree = 0;
            foreach (var Entry in Entries)
            {
                int Count = (Entry.Content.Length + BytesPerGranule - 1) / BytesPerGranule;
                for (int I = 0; I < Count; I++)
                {
                    int Granule = FindFree(Map, ref NextFree);
                    if (Granule < 0)
                        throw new InvalidOperationException("CoCo image is full");
                    Entry.Granules.Add(Granule);
                }

                for (int I = 0; I < Count; I++)
                {
                    int Granule = Entry.Granules[I];
                    if (I + 1 < Count)
                        Map[Granule] = (byte)Entry.Granules[I + 1];
                }

                int LastRemaining = Entry.Content.Length - (Count - 1) * BytesPerGranule;
                int LastSectors = (LastRemaining + SectorSize - 1) / SectorSize;
                int LastBytes = LastRemaining - (LastSectors - 1) * SectorSize;
                if (LastBytes == 0)
                    LastBytes = SectorSize;
                Map[Entry.Granules[Count - 1]] = (byte)(0xC0 | LastSectors);

                for (int I = 0; I < Count; I++)
                {
                    int Granule = Entry.Granules[I];
                    int Offset = GranuleOffset(Granule);
                    int Copy = Math.Min(BytesPerGranule,
                        Entry.Content.Length - I * BytesPerGranule);
                    if (Copy > 0)
                        Array.Copy(Entry.Content, I * BytesPerGranule, FsData, Offset, Copy);
                    if (I + 1 == Count)
                        for (int P = Offset + Copy; P < Offset + BytesPerGranule; P++)
                            FsData[P] = 0;
                }
            }

            Array.Copy(Map, 0, FsData, GranuleMapOffset, Map.Length);

            int EntryIndex = 0;
            foreach (var Entry in Entries)
            {
                int Sector = DirectoryFirstSector + EntryIndex / EntriesPerSector;
                int Slot = EntryIndex % EntriesPerSector;
                int Offset = DirectoryOffset + (Sector - 1) * SectorSize + Slot * EntrySize;

                var Base = Encoding.ASCII.GetBytes(Entry.Base);
                var Ext = Encoding.ASCII.GetBytes(Entry.Ext);
                for (int I = 0; I < 8; I++)
                    FsData[Offset + I] = (I < Base.Length) ? Base[I] : (byte)' ';
                for (int I = 0; I < 3; I++)
                    FsData[Offset + 8 + I] = (I < Ext.Length) ? Ext[I] : (byte)' ';

                FsData[Offset + 11] = Entry.Type;
                FsData[Offset + 12] = Entry.Encoding;
                FsData[Offset + 13] = (byte)Entry.Granules[0];
                int LastRemaining = Entry.Content.Length -
                    (Entry.Granules.Count - 1) * BytesPerGranule;
                int LastSectors = (LastRemaining + SectorSize - 1) / SectorSize;
                int LastBytes = LastRemaining - (LastSectors - 1) * SectorSize;
                if (LastBytes == 0)
                    LastBytes = SectorSize;
                FsData[Offset + 14] = (byte)((LastBytes >> 8) & 0xFF);
                FsData[Offset + 15] = (byte)(LastBytes & 0xFF);
                for (int I = 16; I < 32; I++)
                    FsData[Offset + I] = 0;

                EntryIndex++;
            }
        }

        private static int FindFree(byte[] Map, ref int NextFree)
        {
            for (int I = 0; I < Map.Length; I++)
            {
                int Index = (NextFree + I) % Map.Length;
                if (Map[Index] == Free)
                {
                    NextFree = (Index + 1) % Map.Length;
                    return Index;
                }
            }
            return -1;
        }

        private int GranuleOffset(int Granule)
        {
            int Track = Granule / 2;
            if (Track >= DirectoryTrack)
                Track++;
            return Track * SectorsPerTrack * SectorSize + (Granule & 1) * BytesPerGranule;
        }

        private static byte[] GetContent(FilesystemItem Item)
        {
            if (Item is File File)
                return File.Content ?? Array.Empty<byte>();
            if (Item is SymLink Link)
                return Encoding.ASCII.GetBytes(Link.Target ?? "");
            throw new InvalidOperationException("Unsupported CoCo item: " + Item.ItemType);
        }

        private static void SetType(Entry Entry)
        {
            switch (Entry.Ext)
            {
                case "BAS":
                    Entry.Type = 0x00;
                    Entry.Encoding = 0x00;
                    break;
                case "BIN":
                    Entry.Type = 0x02;
                    Entry.Encoding = 0x00;
                    break;
                case "ASM":
                case "C":
                case "H":
                    Entry.Type = 0x01;
                    Entry.Encoding = 0xFF;
                    break;
                case "TXT":
                    Entry.Type = 0x03;
                    Entry.Encoding = 0xFF;
                    break;
                case "DAT":
                    Entry.Type = 0x01;
                    Entry.Encoding = 0x00;
                    break;
                default:
                    Entry.Type = 0x01;
                    Entry.Encoding = 0x00;
                    break;
            }
        }

        private static int GetTracks(LinuxFilesystem Fs)
        {
            long Size = Fs.FsSize;
            if (Size == 35L * SectorsPerTrack * SectorSize)
                return 35;
            if (Size == 40L * SectorsPerTrack * SectorSize)
                return 40;

            string Text = Fs.GetFilesystemOption("cocodos", "tracks", "35") ?? "35";
            if (Text == "40")
                return 40;
            if (Text == "35")
                return 35;
            throw new InvalidOperationException("CoCo tracks must be 35 or 40");
        }

        private static bool TryParseName(string Name, out string Base, out string Ext)
        {
            Base = null;
            Ext = null;
            if (String.IsNullOrEmpty(Name))
                return false;

            string Upper = Name.ToUpperInvariant();
            int Dot = Upper.IndexOf('.');
            if (Dot >= 0)
            {
                if (Upper.IndexOf('.', Dot + 1) >= 0)
                    return false;
                Base = Upper.Substring(0, Dot);
                Ext = Upper.Substring(Dot + 1);
            }
            else
            {
                Base = Upper;
                Ext = "";
            }

            if ((Base.Length < 1) || (Base.Length > 8) || (Ext.Length > 3))
                return false;
            foreach (char C in Base)
                if (!IsNameChar(C))
                    return false;
            foreach (char C in Ext)
                if (!IsNameChar(C))
                    return false;
            return true;
        }

        private static bool IsNameChar(char C) =>
            (C >= 0x21) && (C <= 0x7E) && (C != '/') && (C != '\\') && (C != ':');
    }
}
