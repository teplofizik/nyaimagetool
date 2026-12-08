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
    /// Builds a fresh NEWDOS/80 data disk in a DMK container: 40 cylinders of 18
    /// double-density sectors, 5-sector granules, 2 granules per lump, the
    /// directory at lump 17 (drive sector 170), a PDRIVE slot 0 and 144
    /// directory entries. Only a data disk is produced (no boot code).
    /// </summary>
    public sealed class Newdos80Writer : Writer
    {
        private const int SectorSize = 256;
        private const int Tracks = 40;
        private const int SectorsPerTrack = 18;
        private const int SectorsPerGranule = 5;
        private const int GranulesPerLump = 2;
        private const int LumpCount = 72;
        private const int BytesPerGranule = SectorsPerGranule * SectorSize;
        private const int DirectoryLump = 17;
        private const int DirectoryGranules = 4;
        private const int DirectorySectors = SectorsPerGranule * DirectoryGranules;
        private const int EntriesPerSector = 8;
        private const int EntrySize = 32;
        private const int DirectoryEntries = 144;
        private const int MaxExtentGranules = GranulesPerLump;
        private const int ExtentsPerEntry = 4;

        private const int DmkHeaderSize = 16;
        private const int DmkTrackLength = 0x1900;
        private const int DmkFirstIdam = 0xAF;
        private const int DmkIdamSpacing = 0x156;
        private const int DmkDataMarkOffset = 0x2C;
        private const int DmkTrackFillEnd = 0xAC;

        private static readonly int[] PhysicalSectors =
        {
            0, 9, 1, 10, 2, 11, 3, 12, 4, 13, 5, 14, 6, 15, 7, 16, 8, 17
        };

        private readonly struct Extent
        {
            public readonly int Lump;
            public readonly int GranuleOffset;
            public readonly int GranuleCount;

            public Extent(int Lump, int GranuleOffset, int GranuleCount)
            {
                this.Lump = Lump;
                this.GranuleOffset = GranuleOffset;
                this.GranuleCount = GranuleCount;
            }
        }

        private sealed class Item
        {
            public string Base;
            public string Ext;
            public byte[] Content;
            public bool ReadOnly;
            public readonly List<Extent> Extents = new List<Extent>();
            public readonly List<int> Locators = new List<int>();
        }

        private byte[] FsData;
        private string DiskName = "NYAIMAGE";
        private string DiskDate = "01/01/80";

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs) =>
            TryPlan(Fs, out _);

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out var Items))
                throw new InvalidOperationException(
                    "NEWDOS/80 supports a flat 8.3 directory, 144 entries and 144 data granules");

            DiskName = SanitizeGatText(
                Fs.GetFilesystemOption("trsdos", "name", "NYAIMAGE") ?? "NYAIMAGE", 8, true);
            DiskDate = SanitizeGatText(
                Fs.GetFilesystemOption("trsdos", "date", "01/01/80") ?? "01/01/80", 8, false);

            var Raw = new byte[(long)Tracks * SectorsPerTrack * SectorSize];
            WriteBootStub(Raw);
            WritePdrive(Raw);
            WriteFileData(Raw, Items);
            WriteDirectory(Raw, Items);
            FsData = WrapDmk(Raw);
        }

        private static void WritePdrive(byte[] Raw)
        {
            var Pdrive = new byte[SectorSize];
            Pdrive[0] = (byte)DirectoryLump;
            Pdrive[1] = (byte)LumpCount;
            Pdrive[3] = (byte)Tracks;
            Pdrive[4] = (byte)SectorsPerTrack;
            Pdrive[5] = (byte)GranulesPerLump;
            Pdrive[8] = (byte)DirectoryLump;
            Pdrive[9] = (byte)DirectoryGranules;
            Pdrive[14] = 0; // data starts at cylinder 0
            Pdrive[15] = 0;
            Array.Copy(Pdrive, 0, Raw, 2 * SectorSize, SectorSize);
        }

        private static void WriteBootStub(byte[] Raw)
        {
            // A data disk is never booted; byte 2 is the directory lump.
            Raw[0] = 0x00;
            Raw[1] = 0xFE;
            Raw[2] = (byte)DirectoryLump;
            Raw[3] = 0xC9;
        }

        private bool TryPlan(LinuxFilesystem Fs, out List<Item> Items)
        {
            Items = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            var Collected = new List<Item>();
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Element in Fs.Fs.Root.Items)
            {
                if ((Element.ItemType != FilesystemItemType.File) &&
                    (Element.ItemType != FilesystemItemType.SymLink))
                    return false;

                if (!TryParseName(Element.ShortFilename, out string Base, out string Ext))
                    return false;

                string Full = Base + "." + Ext;
                if ((Full == "BOOT.SYS") || (Full == "DIR.SYS"))
                    continue;

                if (!Names.Add(Full))
                    return false;

                Collected.Add(new Item
                {
                    Base = Base,
                    Ext = Ext,
                    Content = GetContent(Element),
                    ReadOnly = (Element.Mode & 0x92) == 0
                });
            }

            int TotalGranules = LumpCount * GranulesPerLump;
            var Used = new bool[TotalGranules];
            Used[0] = true; // BOOT/SYS granule 0
            int DirectoryGranule = DirectoryLump * GranulesPerLump;
            for (int Granule = 0; Granule < DirectoryGranules; Granule++)
                Used[DirectoryGranule + Granule] = true;

            int Entries = 2;
            foreach (var Item in Collected)
            {
                int Needed = (Item.Content.Length + BytesPerGranule - 1) / BytesPerGranule;
                var Runs = AllocateRuns(Used, Needed);
                if (Runs == null)
                    return false;

                foreach (var Run in Runs)
                {
                    MarkUsed(Used, Run.Item1, Run.Item2);
                    AddExtents(Item.Extents, Run.Item1, Run.Item2);
                }

                Entries += EntriesFor(Item.Extents.Count);
                if (Entries > DirectoryEntries)
                    return false;
            }

            AssignLocators(Collected);
            Items = Collected;
            return true;
        }

        private static List<(int Start, int Count)> AllocateRuns(bool[] Used, int Needed)
        {
            var Runs = new List<(int Start, int Count)>();
            int Index = 0;
            while (Index < Used.Length)
            {
                if (Used[Index])
                {
                    Index++;
                    continue;
                }

                int Start = Index;
                while ((Index < Used.Length) && !Used[Index])
                    Index++;
                Runs.Add((Start, Index - Start));
            }

            int Free = 0;
            foreach (var Run in Runs)
                Free += Run.Count;
            if (Free < Needed)
                return null;

            if (Needed == 0)
                return new List<(int Start, int Count)>();

            (int Start, int Count)? Best = null;
            foreach (var Run in Runs)
            {
                if ((Run.Count >= Needed) && ((Best == null) || (Run.Count < Best.Value.Count)))
                    Best = Run;
            }

            var Chosen = new List<(int Start, int Count)>();
            if (Best != null)
            {
                Chosen.Add((Best.Value.Start, Needed));
                return Chosen;
            }

            var BySize = new List<(int Start, int Count)>(Runs);
            BySize.Sort((A, B) => B.Count.CompareTo(A.Count));
            int Remaining = Needed;
            foreach (var Run in BySize)
            {
                if (Remaining <= 0)
                    break;
                int Count = Math.Min(Run.Count, Remaining);
                Chosen.Add((Run.Start, Count));
                Remaining -= Count;
            }
            Chosen.Sort((A, B) => A.Start.CompareTo(B.Start));
            return Chosen;
        }

        private static void MarkUsed(bool[] Used, int Start, int Count)
        {
            for (int I = 0; I < Count; I++)
                Used[Start + I] = true;
        }

        /// <summary>
        /// Split a run of free granules into extents that stay inside one lump.
        /// </summary>
        private static void AddExtents(List<Extent> Extents, int Start, int Count)
        {
            int Done = 0;
            while (Done < Count)
            {
                int Granule = Start + Done;
                int Lump = Granule / GranulesPerLump;
                int Offset = Granule % GranulesPerLump;
                int Available = GranulesPerLump - Offset;
                int Length = Math.Min(Math.Min(Available, MaxExtentGranules), Count - Done);
                Extents.Add(new Extent(Lump, Offset, Length));
                Done += Length;
            }
        }

        private static int EntriesFor(int Extents)
        {
            if (Extents <= ExtentsPerEntry)
                return 1;
            return 1 + (Extents - ExtentsPerEntry + ExtentsPerEntry - 1) / ExtentsPerEntry;
        }

        private static void AssignLocators(List<Item> Items)
        {
            var Locators = new List<int>();
            for (int Entry = 0; Entry < EntriesPerSector; Entry++)
                for (int Sector = 0; Sector < DirectorySectors - 2; Sector++)
                    Locators.Add((Entry << 5) | Sector);

            int Next = 2; // 0 is BOOT/SYS, 1 is DIR/SYS
            foreach (var Item in Items)
            {
                int Count = EntriesFor(Item.Extents.Count);
                for (int I = 0; I < Count; I++)
                    Item.Locators.Add(Locators[Next++]);
            }
        }

        private static void WriteFileData(byte[] Raw, List<Item> Items)
        {
            foreach (var Item in Items)
            {
                int Written = 0;
                foreach (var Extent in Item.Extents)
                {
                    for (int Granule = 0; Granule < Extent.GranuleCount; Granule++)
                    {
                        int Absolute = (Extent.Lump * GranulesPerLump +
                            Extent.GranuleOffset + Granule) * SectorsPerGranule;
                        for (int InGranule = 0; InGranule < SectorsPerGranule; InGranule++)
                        {
                            int Offset = (Absolute + InGranule) * SectorSize;
                            int Copy = Math.Min(SectorSize, Item.Content.Length - Written);
                            if (Copy > 0)
                                Array.Copy(Item.Content, Written, Raw, Offset, Copy);
                            Written += SectorSize;
                        }
                    }
                }
            }
        }

        private void WriteDirectory(byte[] Raw, List<Item> Items)
        {
            var Directory = new byte[DirectorySectors * SectorSize];
            WriteGat(Directory, Items);
            WriteSystemEntries(Directory);
            WriteHit(Directory, Items);

            foreach (var Item in Items)
            {
                int Next = 0;
                for (int Group = 0; Group * ExtentsPerEntry < Math.Max(1, Item.Extents.Count);
                     Group++)
                {
                    int First = Group * ExtentsPerEntry;
                    int Count = Math.Min(ExtentsPerEntry, Math.Max(0,
                        Item.Extents.Count - First));
                    int Locator = Item.Locators[Next];
                    int NextLocator = (Next + 1 < Item.Locators.Count) ? Item.Locators[Next + 1] : -1;
                    var Entry = Group == 0
                        ? EncodePrimary(Item, First, Count, NextLocator)
                        : EncodeExtended(Item.Locators[Next - 1], Item, First, Count, NextLocator);
                    WriteEntry(Directory, Locator, Entry);
                    Next++;
                }
            }

            int DirectoryOffset = DirectoryLump * GranulesPerLump * SectorsPerGranule *
                SectorSize;
            Array.Copy(Directory, 0, Raw, DirectoryOffset, Directory.Length);
        }

        private void WriteGat(byte[] Directory, List<Item> Items)
        {
            // One byte per lump; bits 0..GPL-1 are granules, the high bits stay set.
            byte FreeHighBits = (byte)((0xFF << GranulesPerLump) & 0xFF);
            for (int Lump = 0; Lump < LumpCount; Lump++)
                Directory[Lump] = FreeHighBits;

            Directory[0] |= 0x01; // BOOT/SYS granule 0
            int DirectoryGranule = DirectoryLump * GranulesPerLump;
            for (int Granule = 0; Granule < DirectoryGranules; Granule++)
                Directory[DirectoryLump + Granule / GranulesPerLump] |=
                    (byte)(1 << (Granule % GranulesPerLump));

            foreach (var Item in Items)
                foreach (var Extent in Item.Extents)
                    for (int Granule = 0; Granule < Extent.GranuleCount; Granule++)
                        Directory[Extent.Lump] |=
                            (byte)(1 << (Extent.GranuleOffset + Granule));

            // Trailing unused lumps read as 0xFF; the lockout table mirrors the GAT.
            for (int Lump = LumpCount; Lump <= 0xCA; Lump++)
                Directory[Lump] = 0xFF;
            for (int Lump = 0; Lump < Math.Min(LumpCount, 0x60); Lump++)
                Directory[0x60 + Lump] = Directory[Lump];

            Directory[0xCB] = 0x82; // NEWDOS/80
            Directory[0xCC] = 0;
            Directory[0xCD] = 0;
            Directory[0xCE] = 0xE0;
            Directory[0xCF] = 0x42; // blank master password hash

            Array.Copy(Encoding.ASCII.GetBytes(DiskName), 0, Directory, 0xD0, 8);
            Array.Copy(Encoding.ASCII.GetBytes(DiskDate), 0, Directory, 0xD8, 8);
        }

        private static void WriteSystemEntries(byte[] Directory)
        {
            var Boot = new byte[EntrySize];
            EncodeName(Boot, "BOOT", "SYS");
            Boot[0] = 0x5E;
            Boot[16] = 0x96;
            Boot[17] = 0x42;
            Boot[18] = 0x96;
            Boot[19] = 0x42;
            Boot[20] = SectorsPerGranule; // 1280 bytes
            for (int I = 22; I < 32; I++)
                Boot[I] = 0xFF;
            Boot[22] = 0x00; // lump 0
            Boot[23] = 0x00; // granule 0, one granule
            WriteEntry(Directory, 0, Boot);

            var Dir = new byte[EntrySize];
            EncodeName(Dir, "DIR", "SYS");
            Dir[0] = 0x5D;
            Dir[16] = 0x96;
            Dir[17] = 0x42;
            Dir[18] = 0x96;
            Dir[19] = 0x42;
            Dir[20] = (byte)DirectorySectors;
            Dir[21] = 0;
            for (int I = 22; I < 32; I++)
                Dir[I] = 0xFF;
            Dir[22] = (byte)DirectoryLump;
            Dir[23] = (byte)(DirectoryGranules - 1);
            WriteEntry(Directory, 1, Dir);
        }

        private static void WriteHit(byte[] Directory, List<Item> Items)
        {
            int HitOffset = SectorSize;
            Directory[HitOffset + 0x1F] = 10; // 20 directory sectors
            Directory[HitOffset] = 0xA2; // hash("BOOT    SYS")
            Directory[HitOffset + 1] = 0xC4; // hash("DIR     SYS")

            foreach (var Item in Items)
            {
                var Name = new byte[11];
                for (int I = 0; I < 8; I++)
                    Name[I] = (byte)(I < Item.Base.Length ? Item.Base[I] : ' ');
                for (int I = 0; I < 3; I++)
                    Name[8 + I] = (byte)(I < Item.Ext.Length ? Item.Ext[I] : ' ');

                byte Hash = TrsDosReader.HashName(Name);
                foreach (var Locator in Item.Locators)
                    Directory[HitOffset + Locator] = Hash;
            }
        }

        private static byte[] EncodePrimary(Item Item, int First, int Count, int NextLocator)
        {
            var Entry = new byte[EntrySize];
            Entry[0] = (byte)(0x10 | (Item.ReadOnly ? 0x05 : 0x00));
            Entry[3] = (byte)(Item.Content.Length % SectorSize);
            EncodeName(Entry, Item.Base, Item.Ext);
            Entry[16] = 0x96;
            Entry[17] = 0x42;
            Entry[18] = 0x96;
            Entry[19] = 0x42;
            int Sectors = (Item.Content.Length + SectorSize - 1) / SectorSize;
            Entry[20] = (byte)(Sectors & 0xFF);
            Entry[21] = (byte)((Sectors >> 8) & 0xFF);
            for (int I = 22; I < 32; I++)
                Entry[I] = 0xFF;
            WriteExtents(Entry, 22, Item.Extents, First, Count);
            if (NextLocator >= 0)
            {
                Entry[30] = 0xFE;
                Entry[31] = (byte)NextLocator;
            }
            return Entry;
        }

        private static byte[] EncodeExtended(int PreviousLocator, Item Item, int First,
            int Count, int NextLocator)
        {
            var Entry = new byte[EntrySize];
            Entry[0] = 0x90;
            Entry[1] = (byte)PreviousLocator;
            for (int I = 22; I < 32; I++)
                Entry[I] = 0xFF;
            WriteExtents(Entry, 22, Item.Extents, First, Count);
            if (NextLocator >= 0)
            {
                Entry[30] = 0xFE;
                Entry[31] = (byte)NextLocator;
            }
            return Entry;
        }

        private static void WriteExtents(byte[] Entry, int Offset, List<Extent> Extents,
            int First, int Count)
        {
            for (int I = 0; I < Count; I++)
            {
                var Extent = Extents[First + I];
                Entry[Offset + I * 2] = (byte)Extent.Lump;
                Entry[Offset + I * 2 + 1] = (byte)(((Extent.GranuleOffset & 0x07) << 5) |
                    ((Extent.GranuleCount - 1) & 0x1F));
            }
        }

        private static void WriteEntry(byte[] Directory, int Locator, byte[] Entry)
        {
            int Sector = 2 + (Locator & 0x1F);
            int Offset = Sector * SectorSize + (Locator >> 5) * EntrySize;
            Array.Copy(Entry, 0, Directory, Offset, EntrySize);
        }

        private static void EncodeName(byte[] Target, string Base, string Ext)
        {
            for (int I = 0; I < 8; I++)
                Target[5 + I] = (byte)(I < Base.Length ? Base[I] : ' ');
            for (int I = 0; I < 3; I++)
                Target[13 + I] = (byte)(I < Ext.Length ? Ext[I] : ' ');
        }

        private static byte[] GetContent(FilesystemItem Item)
        {
            if (Item is File File)
                return File.Content ?? Array.Empty<byte>();
            if (Item is SymLink Link)
                return Encoding.ASCII.GetBytes(Link.Target ?? "");
            throw new InvalidOperationException("Unsupported NEWDOS/80 item: " + Item.ItemType);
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

            Base = Sanitize(Base);
            Ext = Sanitize(Ext);
            return Base.Length > 0;
        }

        private static string Sanitize(string Field)
        {
            var Chars = new char[Field.Length];
            for (int I = 0; I < Field.Length; I++)
            {
                char C = Field[I];
                Chars[I] = ((C >= 'A') && (C <= 'Z')) || ((C >= '0') && (C <= '9')) ||
                    (C == '_') || (C == '-') || (C == '$') ? C : '_';
            }
            return new string(Chars);
        }

        private static string SanitizeGatText(string Text, int Length, bool LettersOnly)
        {
            var Chars = new char[Length];
            string Upper = (Text ?? "").ToUpperInvariant();
            for (int I = 0; I < Length; I++)
            {
                if (I >= Upper.Length)
                {
                    Chars[I] = ' ';
                    continue;
                }

                char C = Upper[I];
                bool Valid = (C >= 'A' && C <= 'Z') || (C >= '0' && C <= '9') ||
                    (!LettersOnly && (C == '/'));
                Chars[I] = Valid ? C : (LettersOnly ? '_' : '0');
            }
            return new string(Chars);
        }

        private static byte[] WrapDmk(byte[] Raw)
        {
            var Result = new byte[DmkHeaderSize + Tracks * DmkTrackLength];
            Result[0] = 0;
            Result[1] = (byte)Tracks;
            Result[2] = (byte)(DmkTrackLength & 0xFF);
            Result[3] = (byte)((DmkTrackLength >> 8) & 0xFF);
            Result[4] = 0x10; // double density, single sided
            Result[5] = 0;

            for (int Track = 0; Track < Tracks; Track++)
            {
                int Base = DmkHeaderSize + Track * DmkTrackLength;
                for (int Offset = 0x80; Offset < DmkTrackFillEnd; Offset++)
                    Result[Base + Offset] = 0x4E;

                for (int Slot = 0; Slot < SectorsPerTrack; Slot++)
                {
                    int Sector = PhysicalSectors[Slot];
                    int Idam = DmkFirstIdam + Slot * DmkIdamSpacing;
                    int Pointer = 0x8000 | Idam;
                    Result[Base + Slot * 2] = (byte)(Pointer & 0xFF);
                    Result[Base + Slot * 2 + 1] = (byte)((Pointer >> 8) & 0xFF);

                    int Sync = Base + Idam - 3;
                    Result[Sync] = 0xA1;
                    Result[Sync + 1] = 0xA1;
                    Result[Sync + 2] = 0xA1;

                    Result[Base + Idam] = 0xFE;
                    Result[Base + Idam + 1] = (byte)Track;
                    Result[Base + Idam + 2] = 0;
                    Result[Base + Idam + 3] = (byte)Sector;
                    Result[Base + Idam + 4] = 1; // 256 bytes

                    ushort IdCrc = Crc(0xFFFF, 0xA1);
                    IdCrc = Crc(IdCrc, 0xA1);
                    IdCrc = Crc(IdCrc, 0xA1);
                    for (int I = 0; I < 5; I++)
                        IdCrc = Crc(IdCrc, Result[Base + Idam + I]);
                    Result[Base + Idam + 5] = (byte)(IdCrc >> 8);
                    Result[Base + Idam + 6] = (byte)(IdCrc & 0xFF);

                    int DataMark = Idam + DmkDataMarkOffset;
                    for (int Offset = Idam + 7; Offset < DataMark - 3; Offset++)
                        Result[Base + Offset] = 0x4E;
                    Result[Base + DataMark - 3] = 0xA1;
                    Result[Base + DataMark - 2] = 0xA1;
                    Result[Base + DataMark - 1] = 0xA1;
                    Result[Base + DataMark] = 0xFB;

                    int Source = (Track * SectorsPerTrack + Sector) * SectorSize;
                    Array.Copy(Raw, Source, Result, Base + DataMark + 1, SectorSize);

                    ushort DataCrc = Crc(0xFFFF, 0xA1);
                    DataCrc = Crc(DataCrc, 0xA1);
                    DataCrc = Crc(DataCrc, 0xA1);
                    DataCrc = Crc(DataCrc, 0xFB);
                    for (int I = 0; I < SectorSize; I++)
                        DataCrc = Crc(DataCrc, Raw[Source + I]);
                    Result[Base + DataMark + 1 + SectorSize] = (byte)(DataCrc >> 8);
                    Result[Base + DataMark + 2 + SectorSize] = (byte)(DataCrc & 0xFF);
                }
            }
            return Result;
        }

        private static ushort Crc(ushort Crc, byte Value)
        {
            Crc ^= (ushort)(Value << 8);
            for (int Bit = 0; Bit < 8; Bit++)
                Crc = (Crc & 0x8000) != 0
                    ? (ushort)((Crc << 1) ^ 0x1021)
                    : (ushort)(Crc << 1);
            return Crc;
        }
    }
}
