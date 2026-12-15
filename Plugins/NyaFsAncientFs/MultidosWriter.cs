using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh MultiDOS 1.6 data disk in a DMK container: 40 cylinders of
    /// 10 single-density sectors, five-sector granules (two per cylinder), the
    /// GAT and HIT in cylinder 17, 64 directory entries, MultiDOS's NoDOS/Ind
    /// marker and a data-disk boot stub.
    /// </summary>
    public sealed class MultidosWriter : Writer
    {
        private const int SectorSize = 256;
        private const int Tracks = 40;
        private const int SectorsPerTrack = 10;
        private const int GranulesPerTrack = 2;
        private const int SectorsPerGranule = 5;
        private const int BytesPerGranule = SectorsPerGranule * SectorSize;
        private const int DirectoryTrack = 17;
        private const int DirectorySectors = 10;
        private const int EntriesPerSector = 8;
        private const int EntrySize = 32;
        private const int DirectoryEntries = 64;
        private const int MaxExtentGranules = GranulesPerTrack;
        private const int ExtentsPerEntry = 4;

        private const int DmkHeaderSize = 16;
        private const int DmkTrackLength = 0xCC0;
        private const int DmkFirstIdam = 0x94;
        private const int DmkIdamSpacing = 0x12D;
        private const int DmkDataMarkOffset = 0x18;
        private const int DmkTrackFillEnd = 0x92;

        private static readonly int[] PhysicalSectors =
        {
            0, 5, 1, 6, 2, 7, 3, 8, 4, 9
        };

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

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs) =>
            TryPlan(Fs, out _);

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out var Items))
                throw new InvalidOperationException(
                    "MultiDOS supports a flat 8.3 directory, 64 entries and the free granules on the resident template");

            DiskName = SanitizeGatText(
                Fs.GetFilesystemOption("trsdos", "name", "NYAIMAGE") ?? "NYAIMAGE", 8, true);
            DiskDate = SanitizeGatText(
                Fs.GetFilesystemOption("trsdos", "date", "01/01/80") ?? "01/01/80", 8, false);

            // Start from the real MultiDOS 1.6 resident disk, then add the user
            // files without touching the system entries.
            var Raw = (byte[])LoadTemplate().Clone();
            WriteNameDate(Raw);
            WriteFileData(Raw, Items);
            WriteUserEntries(Raw, Items);
            FsData = WrapDmk(Raw);
        }

        private static byte[] Template;

        private static byte[] LoadTemplate()
        {
            if (Template != null)
                return Template;

            using var Stream = typeof(MultidosWriter).Assembly.GetManifestResourceStream(
                "NyaFsAncientFs.multidos16.raw.gz");
            if (Stream == null)
                throw new InvalidOperationException("MultiDOS 1.6 template resource is missing");

            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Memory = new MemoryStream();
            Gzip.CopyTo(Memory);
            Template = Memory.ToArray();
            if (Template.Length != Tracks * SectorsPerTrack * SectorSize)
                throw new InvalidOperationException("MultiDOS 1.6 template has an unexpected size");
            return Template;
        }

        private static long GatOffset => (long)DirectoryTrack * SectorsPerTrack * SectorSize;
        private static long HitOffset => GatOffset + SectorSize;

        private void WriteNameDate(byte[] Raw)
        {
            // The GAT name and date are set on the template.
            Array.Copy(Encoding.ASCII.GetBytes(DiskName), 0, Raw, GatOffset + 0xD0, 8);
            Array.Copy(Encoding.ASCII.GetBytes(DiskDate), 0, Raw, GatOffset + 0xD8, 8);
        }

        private static void WriteUserEntries(byte[] Raw, List<Item> Items)
        {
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
                    WriteEntryAt(Raw, Locator, Entry);
                    Raw[HitOffset + Locator] = HashItem(Item);
                    Next++;
                }

                foreach (var Extent in Item.Extents)
                    for (int Granule = 0; Granule < Extent.GranuleCount; Granule++)
                        Raw[GatOffset + Extent.Cylinder] |=
                            (byte)(1 << (Extent.GranuleOffset + Granule));
            }
        }

        private static void WriteEntryAt(byte[] Raw, int Locator, byte[] Entry)
        {
            int Sector = 2 + (Locator & 0x1F);
            long Offset = ((long)DirectoryTrack * SectorsPerTrack + Sector) * SectorSize +
                (Locator >> 5) * EntrySize;
            Array.Copy(Entry, 0, Raw, Offset, EntrySize);
        }

        private static byte HashItem(Item Item)
        {
            var Name = new byte[11];
            for (int I = 0; I < 8; I++)
                Name[I] = (byte)(I < Item.Base.Length ? Item.Base[I] : ' ');
            for (int I = 0; I < 3; I++)
                Name[8 + I] = (byte)(I < Item.Ext.Length ? Item.Ext[I] : ' ');
            return TrsDosReader.HashName(Name);
        }

        private static bool TryReadTemplate(out bool[] Used, out List<int> Slots,
            out HashSet<string> SystemNames)
        {
            Used = null;
            Slots = null;
            SystemNames = null;
            var Raw = LoadTemplate();
            Used = new bool[Tracks * GranulesPerTrack];
            for (int Lump = 0; Lump < Tracks; Lump++)
                for (int Granule = 0; Granule < GranulesPerTrack; Granule++)
                    if ((Raw[GatOffset + Lump] & (1 << Granule)) != 0)
                        Used[Lump * GranulesPerTrack + Granule] = true;

            Slots = new List<int>();
            SystemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int EntrySectors = DirectorySectors - 2;
            for (int Sector = 0; Sector < EntrySectors; Sector++)
            {
                for (int Entry = 0; Entry < EntriesPerSector; Entry++)
                {
                    long Offset = ((long)DirectoryTrack * SectorsPerTrack + 2 + Sector) *
                        SectorSize + Entry * EntrySize;
                    byte Attr = Raw[Offset];
                    if ((Attr & 0x10) != 0)
                    {
                        var Name = new string(new[] {
                            (char)Raw[Offset + 5], (char)Raw[Offset + 6], (char)Raw[Offset + 7],
                            (char)Raw[Offset + 8], (char)Raw[Offset + 9], (char)Raw[Offset + 10],
                            (char)Raw[Offset + 11], (char)Raw[Offset + 12], (char)Raw[Offset + 13],
                            (char)Raw[Offset + 14], (char)Raw[Offset + 15] });
                        SystemNames.Add(Name);
                    }
                    else if (Entry >= 2)
                    {
                        Slots.Add((Entry << 5) | Sector);
                    }
                }
            }
            return true;
        }

        private static string RawName(string Base, string Ext)
        {
            var Chars = new char[11];
            for (int I = 0; I < 8; I++)
                Chars[I] = I < Base.Length ? Base[I] : ' ';
            for (int I = 0; I < 3; I++)
                Chars[8 + I] = I < Ext.Length ? Ext[I] : ' ';
            return new string(Chars);
        }

        private static void AssignLocators(List<Item> Items, List<int> Slots)
        {
            int Next = 0;
            foreach (var Item in Items)
            {
                int Count = EntriesFor(Item.Extents.Count);
                for (int I = 0; I < Count; I++)
                {
                    if (Next >= Slots.Count)
                        throw new InvalidOperationException("MultiDOS directory is full");
                    Item.Locators.Add(Slots[Next++]);
                }
            }
        }

        private static void WriteBootStub(byte[] Raw)
        {
            // MultiDOS 1.5/1.6 data-disk stub, from byte 3 on.
            Raw[0] = 0x00;
            Raw[1] = 0xFE;
            Raw[2] = (byte)DirectoryTrack;
            byte[] Stub = { 0xCD, 0x0B, 0x00, 0x11, 0x2E, 0x00, 0x19, 0x7E, 0x23, 0xB7 };
            Array.Copy(Stub, 0, Raw, 3, Stub.Length);
        }

        private bool TryPlan(LinuxFilesystem Fs, out List<Item> Items)
        {
            Items = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            if (!TryReadTemplate(out var Used, out var Slots, out var SystemNames))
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
                // System files are already on the resident template.
                if ((Full == "BOOT.SYS") || (Full == "DIR.SYS"))
                    continue;
                if (SystemNames.Contains(RawName(Base, Ext)))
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

            int Entries = 0;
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
                if (Entries > Slots.Count)
                    return false;
            }

            AssignLocators(Collected, Slots);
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
        /// Split a run of free granules into extents that stay inside one
        /// cylinder, which is how TRSDOS allocates them.
        /// </summary>
        private static void AddExtents(List<Extent> Extents, int Start, int Count)
        {
            int Done = 0;
            while (Done < Count)
            {
                int Granule = Start + Done;
                int Cylinder = Granule / GranulesPerTrack;
                int Offset = Granule % GranulesPerTrack;
                int Available = GranulesPerTrack - Offset;
                int Length = Math.Min(Math.Min(Available, MaxExtentGranules), Count - Done);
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

        private static void AssignLocators(List<Item> Items)
        {
            var Locators = new List<int>();
            for (int Entry = 0; Entry < EntriesPerSector; Entry++)
                for (int Sector = 0; Sector < DirectorySectors - 2; Sector++)
                    Locators.Add((Entry << 5) | Sector);

            int Next = 3; // 0 is BOOT/SYS, 1 is DIR/SYS, 2 is NoDOS/Ind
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
                        int Sector = Extent.GranuleOffset + Granule;
                        int Track = Extent.Cylinder;
                        for (int InGranule = 0; InGranule < SectorsPerGranule; InGranule++)
                        {
                            int Offset = ((Track * SectorsPerTrack) + (Sector * SectorsPerGranule) +
                                InGranule) * SectorSize;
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
                for (int Group = 0; Group * ExtentsPerEntry < Math.Max(1, Item.Extents.Count); Group++)
                {
                    int First = Group * ExtentsPerEntry;
                    int Count = Math.Min(ExtentsPerEntry, Math.Max(0, Item.Extents.Count - First));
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
            byte FreeHighBits = (byte)((0xFF << GranulesPerTrack) & 0xFF);
            for (int Cylinder = 0; Cylinder < Tracks; Cylinder++)
                Directory[Cylinder] = FreeHighBits;

            Directory[0] |= 0x01; // BOOT/SYS granule
            for (int Granule = 0; Granule < GranulesPerTrack; Granule++)
                Directory[DirectoryTrack] |= (byte)(1 << Granule);

            foreach (var Item in Items)
                foreach (var Extent in Item.Extents)
                    for (int Granule = 0; Granule < Extent.GranuleCount; Granule++)
                        Directory[Extent.Cylinder] |=
                            (byte)(1 << (Extent.GranuleOffset + Granule));

            for (int I = Tracks; I < 0x60; I++)
                Directory[I] = 0xFF;
            for (int Cylinder = 0; Cylinder < Tracks; Cylinder++)
                Directory[0x60 + Cylinder] = FreeHighBits;
            for (int I = 0x60 + Tracks; I <= 0xCA; I++)
                Directory[I] = 0xFF;

            Directory[0xCB] = 0x16; // MultiDOS 1.6
            Directory[0xCC] = (byte)Tracks; // counts form: lumps
            Directory[0xCD] = (byte)Tracks; // counts form: cylinders
            Directory[0xCE] = 0xE0;
            Directory[0xCF] = 0x42; // blank master password hash

            Array.Copy(Encoding.ASCII.GetBytes(DiskName), 0, Directory, 0xD0, 8);
            Array.Copy(Encoding.ASCII.GetBytes(DiskDate), 0, Directory, 0xD8, 8);
        }

        private static void WriteSystemEntries(byte[] Directory)
        {
            var Boot = new byte[EntrySize];
            EncodeName(Boot, "BOOT", "SYS");
            Boot[0] = 0x5E; // system, invisible, in use, protection level 6
            Boot[16] = 0x96;
            Boot[17] = 0x42;
            Boot[18] = 0x96;
            Boot[19] = 0x42;
            Boot[20] = 5; // five boot sectors (1280 bytes)
            for (int I = 22; I < 32; I++)
                Boot[I] = 0xFF;
            Boot[22] = 0x00; // cylinder 0
            Boot[23] = 0x00; // first granule 0, one granule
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

            // MultiDOS FORMAT's NoDOS/Ind marker, at DEC 2.
            var Marker = new byte[EntrySize];
            EncodeName(Marker, "NoDOS", "Ind");
            Marker[0] = 0x5F;
            for (int I = 22; I < 32; I++)
                Marker[I] = 0xFF;
            WriteEntry(Directory, 2, Marker);
        }

        private static void WriteHit(byte[] Directory, List<Item> Items)
        {
            int HitOffset = SectorSize; // sector 1
            Directory[HitOffset] = 0xA2; // hash("BOOT    SYS")
            Directory[HitOffset + 1] = 0x2C; // MultiDOS's old DIR/SYS hash
            Directory[HitOffset + 2] = 0x94; // hash("NoDOS   Ind")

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

        private static byte[] EncodeExtended(int PreviousLocator, Item Item, int First, int Count,
            int NextLocator)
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

        private static byte[] WrapDmk(byte[] Raw)
        {
            var Result = new byte[DmkHeaderSize + Tracks * DmkTrackLength];
            Result[0] = 0;
            Result[1] = (byte)Tracks;
            Result[2] = (byte)(DmkTrackLength & 0xFF);
            Result[3] = (byte)((DmkTrackLength >> 8) & 0xFF);
            Result[4] = 0x50; // single density, single sided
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
