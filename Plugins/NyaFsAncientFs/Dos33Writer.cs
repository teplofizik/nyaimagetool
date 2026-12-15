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
    /// Builds a fresh Apple II DOS 3.3 image (35 or 40 tracks, 16 sectors of
    /// 256 bytes).  The catalog is at track 17 (sectors 15..1), the VTOC at
    /// 17/0 and files are stored as contiguous TS-list chains plus data sectors.
    /// DOS 3.3 has a flat namespace.
    /// </summary>
    public sealed class Dos33Writer : Writer
    {
        private const int SectorSize = 256;
        private const int SectorsPerTrack = 16;
        private const int VtocTrack = 17;
        private const int CatalogSectors = 15;
        private const int EntriesPerCatalogSector = 7;
        private const int MaxFiles = CatalogSectors * EntriesPerCatalogSector;
        private const int TsPairsPerSector = 122;

        private sealed class Entry
        {
            public string Name;
            public byte Type;
            public bool Locked;
            public byte[] Content;
            public int FirstTrack;
            public int FirstSector;
            public int SectorCount;
        }

        private byte[] FsData;
        private int Tracks;
        private bool[,] Used;
        private int AllocTrack;
        private int AllocSector;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            foreach (var Item in Fs.Fs.Root.Items)
            {
                if (Item.ItemType == FilesystemItemType.Directory)
                    return false;
                if ((Item.ItemType != FilesystemItemType.File) && (Item.ItemType != FilesystemItemType.SymLink))
                    return false;
                if ((Item.ShortFilename == null) || (Item.ShortFilename.Length == 0) ||
                    (Item.ShortFilename.Length > 30))
                    return false;
            }
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "DOS 3.3 supports a flat root directory and file names up to 30 characters");

            Tracks = GetTracks(Fs);
            int Volume = GetVolume(Fs);
            byte Type = GetType(Fs);

            var Entries = new List<Entry>();
            foreach (var Item in Fs.Fs.Root.Items)
                Entries.Add(CreateEntry(Item, Type));

            if (Entries.Count > MaxFiles)
                throw new InvalidOperationException($"DOS 3.3 supports at most {MaxFiles} files");

            var Image = new byte[Tracks * SectorsPerTrack * SectorSize];
            Used = new bool[Tracks, SectorsPerTrack];

            // Track 0 is reserved for boot/DOS, track 17 for the VTOC/catalog.
            for (int Sector = 0; Sector < SectorsPerTrack; Sector++)
            {
                Used[0, Sector] = true;
                Used[VtocTrack, Sector] = true;
            }

            AllocTrack = Tracks - 1;
            AllocSector = SectorsPerTrack - 1;

            foreach (var Entry in Entries)
                WriteFile(Image, Entry);

            WriteCatalog(Image, Entries);
            WriteVtoc(Image, Volume);

            FsData = Image;
        }

        private static int GetTracks(LinuxFilesystem Fs)
        {
            long Size = Fs.FsSize;
            if ((Size == 35L * SectorsPerTrack * SectorSize) || (Size == 40L * SectorsPerTrack * SectorSize))
                return (Size == 40L * SectorsPerTrack * SectorSize) ? 40 : 35;

            string Text = Fs.GetFilesystemOption("dos33", "tracks", "35");
            return (Text == "40") ? 40 : 35;
        }

        private static int GetVolume(LinuxFilesystem Fs)
        {
            string Text = Fs.GetFilesystemOption("dos33", "volume", "254");
            if (!int.TryParse(Text, out int Volume) || (Volume < 1) || (Volume > 254))
                Volume = 254;
            return Volume;
        }

        private static byte GetType(LinuxFilesystem Fs)
        {
            string Text = Fs.GetFilesystemOption("dos33", "type", "B");
            switch (Text)
            {
                case "T": return 0x00;
                case "I": return 0x01;
                case "A": return 0x02;
                case "S": return 0x08;
                case "R": return 0x10;
                default: return 0x04;
            }
        }

        private static Entry CreateEntry(FilesystemItem Item, byte Type)
        {
            byte[] Content;
            if (Item is File File)
                Content = File.Content ?? Array.Empty<byte>();
            else if (Item is SymLink Link)
                Content = Encoding.ASCII.GetBytes(Link.Target ?? "");
            else
                throw new InvalidOperationException("Unsupported DOS 3.3 item: " + Item.ItemType);

            string Name = Item.ShortFilename ?? "";
            if ((Name.Length == 0) || (Name.Length > 30))
                throw new InvalidOperationException("Invalid DOS 3.3 file name: " + Name);

            if (Content.Length == 0)
                throw new InvalidOperationException(
                    "DOS 3.3 cannot store zero-length files: " + Item.ShortFilename);

            return new Entry
            {
                Name = Name,
                Type = Type,
                Locked = (Item.Mode & 0x92) == 0,
                Content = Content
            };
        }

        private void WriteFile(byte[] Image, Entry Entry)
        {
            int DataSectors = (Entry.Content.Length + SectorSize - 1) / SectorSize;
            if (DataSectors == 0)
            {
                Entry.FirstTrack = 0;
                Entry.FirstSector = 0;
                Entry.SectorCount = 0;
                return;
            }

            var DataSectorsList = new List<(int Track, int Sector)>();
            for (int I = 0; I < DataSectors; I++)
                DataSectorsList.Add(Allocate());

            int TsSectors = (DataSectors + TsPairsPerSector - 1) / TsPairsPerSector;
            var TsList = new List<(int Track, int Sector)>();
            for (int I = 0; I < TsSectors; I++)
                TsList.Add(Allocate());

            // Data sectors.
            for (int I = 0; I < DataSectors; I++)
            {
                var (Track, Sector) = DataSectorsList[I];
                int Offset = (Track * SectorsPerTrack + Sector) * SectorSize;
                int Length = Math.Min(SectorSize, Entry.Content.Length - I * SectorSize);
                Array.Copy(Entry.Content, I * SectorSize, Image, Offset, Length);
            }

            // TS lists: next TS pointer at bytes 0/1, 122 pairs from 0x0C.
            for (int List = 0; List < TsSectors; List++)
            {
                var (Track, Sector) = TsList[List];
                int Offset = (Track * SectorsPerTrack + Sector) * SectorSize;

                if (List + 1 < TsSectors)
                {
                    Image[Offset] = (byte)TsList[List + 1].Track;
                    Image[Offset + 1] = (byte)TsList[List + 1].Sector;
                }

                int First = List * TsPairsPerSector;
                int Count = Math.Min(TsPairsPerSector, DataSectors - First);
                for (int I = 0; I < Count; I++)
                {
                    var (DataTrack, DataSector) = DataSectorsList[First + I];
                    Image[Offset + 0x0C + I * 2] = (byte)DataTrack;
                    Image[Offset + 0x0D + I * 2] = (byte)DataSector;
                }
            }

            Entry.FirstTrack = TsList[0].Track;
            Entry.FirstSector = TsList[0].Sector;
            Entry.SectorCount = DataSectors;
        }

        private (int Track, int Sector) Allocate()
        {
            while (AllocTrack >= 1)
            {
                if ((AllocTrack == VtocTrack) || Used[AllocTrack, AllocSector])
                {
                    AllocSector--;
                    if (AllocSector < 0)
                    {
                        AllocSector = SectorsPerTrack - 1;
                        AllocTrack--;
                    }
                    continue;
                }

                var Result = (AllocTrack, AllocSector);
                Used[AllocTrack, AllocSector] = true;
                AllocSector--;
                if (AllocSector < 0)
                {
                    AllocSector = SectorsPerTrack - 1;
                    AllocTrack--;
                }
                return Result;
            }

            throw new InvalidOperationException("DOS 3.3 image is full");
        }

        private void WriteCatalog(byte[] Image, List<Entry> Entries)
        {
            for (int I = 0; I < CatalogSectors; I++)
            {
                int Track = VtocTrack;
                int Sector = CatalogSectors - I;
                int Offset = (Track * SectorsPerTrack + Sector) * SectorSize;

                if (I + 1 < CatalogSectors)
                {
                    Image[Offset + 1] = VtocTrack;
                    Image[Offset + 2] = (byte)(CatalogSectors - I - 1);
                }

                for (int E = 0; E < EntriesPerCatalogSector; E++)
                {
                    int Index = I * EntriesPerCatalogSector + E;
                    if (Index >= Entries.Count)
                        break;

                    var Entry = Entries[Index];
                    int EntryOffset = Offset + 0x0B + E * 0x23;

                    Image[EntryOffset] = (byte)Entry.FirstTrack;
                    Image[EntryOffset + 1] = (byte)Entry.FirstSector;
                    Image[EntryOffset + 2] = (byte)(Entry.Type | (Entry.Locked ? 0x80 : 0));

                    var Name = Encoding.ASCII.GetBytes(Entry.Name);
                    for (int C = 0; C < 30; C++)
                    {
                        // DOS 3.3 stores every name character with bit 7 set
                        // and pads the 30-byte field with 0xA0.
                        byte B = (C < Name.Length) ? (byte)(Name[C] | 0x80) : (byte)0xA0;
                        Image[EntryOffset + 3 + C] = B;
                    }

                    Image[EntryOffset + 33] = (byte)(Entry.SectorCount & 0xFF);
                    Image[EntryOffset + 34] = (byte)((Entry.SectorCount >> 8) & 0xFF);
                }
            }
        }

        private void WriteVtoc(byte[] Image, int Volume)
        {
            int Offset = VtocTrack * SectorsPerTrack * SectorSize;

            Image[Offset + 0x01] = VtocTrack;
            Image[Offset + 0x02] = CatalogSectors;
            Image[Offset + 0x03] = 3;
            Image[Offset + 0x06] = (byte)Volume;
            Image[Offset + 0x27] = TsPairsPerSector;
            Image[Offset + 0x30] = VtocTrack;
            Image[Offset + 0x31] = 1;
            Image[Offset + 0x34] = (byte)Tracks;
            Image[Offset + 0x35] = SectorsPerTrack;
            Image[Offset + 0x36] = SectorSize & 0xFF;
            Image[Offset + 0x37] = (SectorSize >> 8) & 0xFF;

            for (int Track = 0; Track < Tracks; Track++)
            {
                for (int Sector = 0; Sector < SectorsPerTrack; Sector++)
                {
                    if (Track >= 50)
                        break;

                    int Base = Offset + 0x38 + Track * 4;
                    int ByteIndex;
                    int Bit;
                    if (Sector < 8)
                    {
                        ByteIndex = 1;
                        Bit = Sector;
                    }
                    else if (Sector < 16)
                    {
                        ByteIndex = 0;
                        Bit = Sector - 8;
                    }
                    else if (Sector < 24)
                    {
                        ByteIndex = 3;
                        Bit = Sector - 16;
                    }
                    else
                    {
                        ByteIndex = 2;
                        Bit = Sector - 24;
                    }

                    if (!Used[Track, Sector])
                        Image[Base + ByteIndex] |= (byte)(1 << Bit);
                }
            }
        }
    }
}
