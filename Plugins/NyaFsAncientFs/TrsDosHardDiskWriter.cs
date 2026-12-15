using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Text;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh LDOS 5 / LS-DOS 6 hard disk partition as a linear volume:
    /// one logical side whose cylinders are the partition's heads × 32 sectors.
    /// The GAT uses one byte per cylinder, granules are per cylinder (usually 8)
    /// and the media data block (03 RSH) records the partition's shape.
    /// </summary>
    public sealed class TrsDosHardDiskWriter : Writer
    {
        private const int SectorSize = 256;
        private const int EntrySize = 32;
        private const int EntriesPerSector = 8;
        private const int ExtentsPerEntry = 4;
        private const int DirectorySectors = 34; // GAT + HIT + 32 entry sectors
        private const int DirectoryEntries = (DirectorySectors - 2) * EntriesPerSector;

        private readonly int Tracks;
        private readonly int SectorsPerTrack;
        private readonly int GranulesPerTrack;
        private readonly int SectorsPerGranule;
        private readonly int BytesPerGranule;
        private readonly int DirectoryTrack;
        private readonly byte GatVersion;
        private readonly int StartCylinder;
        private readonly int StartHead;
        private readonly byte[] BootSector;

        private readonly struct Extent
        {
            public readonly int Cylinder;
            public readonly int GranuleOffset;
            public readonly int GranuleCount;

            public Extent(int Cylinder, int GranuleOffset, int GranuleCount)
            {
                this.Cylinder = Cylinder;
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

        public TrsDosHardDiskWriter(int Cylinders, int Heads, int DirectoryCylinder,
            int Granules, int SectorsPerGranule, byte GatVersion = 0x63,
            int StartCylinder = 0, int StartHead = 0, byte[] BootSector = null)
        {
            if ((Cylinders < 2) || (Cylinders > 203) || (Heads < 1) || (Heads > 16) ||
                (DirectoryCylinder < 0) || (DirectoryCylinder >= Cylinders) ||
                (Granules < 1) || (Granules > 8) || (SectorsPerGranule < 1))
                throw new ArgumentOutOfRangeException(nameof(Cylinders),
                    "Invalid TRSDOS hard disk geometry");

            Tracks = Cylinders;
            SectorsPerTrack = Heads * 32;
            GranulesPerTrack = Granules;
            this.SectorsPerGranule = SectorsPerGranule;
            BytesPerGranule = SectorsPerGranule * SectorSize;
            DirectoryTrack = DirectoryCylinder;

            if (Granules * SectorsPerGranule != SectorsPerTrack)
                throw new ArgumentOutOfRangeException(nameof(Granules),
                    "Granules do not cover a hard disk cylinder");

            this.GatVersion = GatVersion;
            this.StartCylinder = StartCylinder;
            this.StartHead = StartHead;
            this.BootSector = BootSector;
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs) =>
            TryPlan(Fs, out _);

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out var Items))
                throw new InvalidOperationException(
                    "TRSDOS hard disk supports a flat 8.3 directory, 256 entries and the free granules");

            DiskName = SanitizeGatText(
                Fs.GetFilesystemOption("trsdos", "name", "NYAIMAGE") ?? "NYAIMAGE", 8, true);
            DiskDate = SanitizeGatText(
                Fs.GetFilesystemOption("trsdos", "date", "01/01/80") ?? "01/01/80", 8, false);

            var Raw = new byte[(long)Tracks * SectorsPerTrack * SectorSize];
            WriteBootStub(Raw);
            WriteFileData(Raw, Items);
            WriteDirectory(Raw, Items);
            FsData = Raw;
        }

        private void WriteBootStub(byte[] Raw)
        {
            // Keep the partition's boot code, only fixing the directory cylinder.
            if ((BootSector != null) && (BootSector.Length >= 256))
                Array.Copy(BootSector, 0, Raw, 0, 256);

            Raw[0] = 0x00;
            Raw[1] = 0xFE;
            Raw[2] = (byte)DirectoryTrack;
            Raw[3] = 0xF3;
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

            var Used = new bool[Tracks * GranulesPerTrack];
            Used[0] = true;
            for (int Granule = 0; Granule < GranulesPerTrack; Granule++)
                Used[DirectoryTrack * GranulesPerTrack + Granule] = true;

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

        private void AddExtents(List<Extent> Extents, int Start, int Count)
        {
            int Done = 0;
            while (Done < Count)
            {
                int Granule = Start + Done;
                int Cylinder = Granule / GranulesPerTrack;
                int Offset = Granule % GranulesPerTrack;
                int Available = GranulesPerTrack - Offset;
                int Length = Math.Min(Available, Count - Done);
                Extents.Add(new Extent(Cylinder, Offset, Length));
                Done += Length;
            }
        }

        private static int EntriesFor(int Extents)
        {
            if (Extents <= ExtentsPerEntry)
                return 1;
            return 1 + (Extents - ExtentsPerEntry + ExtentsPerEntry - 1) / ExtentsPerEntry;
        }

        private void AssignLocators(List<Item> Items)
        {
            var Locators = new List<int>();
            for (int Entry = 0; Entry < EntriesPerSector; Entry++)
                for (int Sector = 0; Sector < DirectorySectors - 2; Sector++)
                    Locators.Add((Entry << 5) | Sector);

            int Next = 2;
            foreach (var Item in Items)
            {
                int Count = EntriesFor(Item.Extents.Count);
                for (int I = 0; I < Count; I++)
                    Item.Locators.Add(Locators[Next++]);
            }
        }

        private void WriteFileData(byte[] Raw, List<Item> Items)
        {
            foreach (var Item in Items)
            {
                int Written = 0;
                foreach (var Extent in Item.Extents)
                {
                    for (int Granule = 0; Granule < Extent.GranuleCount; Granule++)
                    {
                        int Absolute = Extent.Cylinder * SectorsPerTrack +
                            (Extent.GranuleOffset + Granule) * SectorsPerGranule;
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

            int DirectoryOffset = DirectoryTrack * SectorsPerTrack * SectorSize;
            Array.Copy(Directory, 0, Raw, DirectoryOffset, Directory.Length);
        }

        private void WriteGat(byte[] Directory, List<Item> Items)
        {
            // Hard disk GAT: one byte per cylinder (lump), free = 0x00.
            for (int Cylinder = 0; Cylinder < Tracks; Cylinder++)
                Directory[Cylinder] = 0x00;
            for (int I = Tracks; I <= 0xCA; I++)
                Directory[I] = 0xFF;

            Directory[0] |= 0x01; // the boot granule
            for (int Granule = 0; Granule < GranulesPerTrack; Granule++)
                Directory[DirectoryTrack] |= (byte)(1 << Granule);

            foreach (var Item in Items)
                foreach (var Extent in Item.Extents)
                    for (int Granule = 0; Granule < Extent.GranuleCount; Granule++)
                        Directory[Extent.Cylinder] |=
                            (byte)(1 << (Extent.GranuleOffset + Granule));

            Directory[0xCB] = GatVersion;
            Directory[0xCC] = (byte)Math.Max(0, Math.Min(255, Tracks - 35));
            Directory[0xCD] = (byte)(0x80 | ((GranulesPerTrack - 1) & 0x07));
            Directory[0xCE] = 0xE0;
            Directory[0xCF] = 0x42;

            Directory[0xF5] = 0x03;
            Directory[0xF6] = (byte)'R';
            Directory[0xF7] = (byte)'S';
            Directory[0xF8] = (byte)'H';
            Directory[0xF9] = (byte)(0x0C | ((StartCylinder >> 8) & 0x03));
            Directory[0xFA] = (byte)(0x10 | (StartHead & 0x0F));
            Directory[0xFB] = (byte)(StartCylinder & 0xFF);
            Directory[0xFC] = (byte)(Tracks - 1);
            int Heads = SectorsPerTrack / 32;
            Directory[0xFD] = (byte)(((Heads - 1) << 5) | 31);
            Directory[0xFE] = (byte)(((GranulesPerTrack - 1) << 5) |
                (SectorsPerGranule - 1));
            Directory[0xFF] = (byte)DirectoryTrack;

            Array.Copy(Encoding.ASCII.GetBytes(DiskName), 0, Directory, 0xD0, 8);
            Array.Copy(Encoding.ASCII.GetBytes(DiskDate), 0, Directory, 0xD8, 8);
        }

        private void WriteSystemEntries(byte[] Directory)
        {
            var Boot = new byte[EntrySize];
            EncodeName(Boot, "BOOT", "SYS");
            Boot[0] = 0x5E;
            Boot[16] = 0x96;
            Boot[17] = 0x42;
            Boot[18] = 0x96;
            Boot[19] = 0x42;
            Boot[20] = 5;
            for (int I = 22; I < 32; I++)
                Boot[I] = 0xFF;
            Boot[22] = 0x00;
            Boot[23] = 0x00;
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
            Dir[22] = (byte)DirectoryTrack;
            Dir[23] = (byte)(GranulesPerTrack - 1);
            WriteEntry(Directory, 1, Dir);
        }

        private static void WriteHit(byte[] Directory, List<Item> Items)
        {
            int HitOffset = SectorSize;
            Directory[HitOffset] = 0xA2;
            Directory[HitOffset + 1] = 0xC4;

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
                Entry[Offset + I * 2] = (byte)Extent.Cylinder;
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
            if (Item is FsFile File)
                return File.Content ?? Array.Empty<byte>();
            if (Item is SymLink Link)
                return Encoding.ASCII.GetBytes(Link.Target ?? "");
            throw new InvalidOperationException("Unsupported TRSDOS item: " + Item.ItemType);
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
    }
}
