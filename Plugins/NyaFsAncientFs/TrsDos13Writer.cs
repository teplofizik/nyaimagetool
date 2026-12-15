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
    /// Builds a fresh TRS-80 Model III TRSDOS 1.3 data disk in a DMK
    /// container: 40 cylinders of 18 double-density sectors numbered from 1,
    /// granules of three sectors (six per cylinder), the GAT and HIT in
    /// cylinder 17 and 80 directory entries of 48 bytes with 13 extents.
    /// </summary>
    public sealed class TrsDos13Writer : Writer
    {
        private const int SectorSize = 256;
        private const int Tracks = 40;
        private const int SectorsPerTrack = 18;
        private const int GranulesPerTrack = 6;
        private const int SectorsPerGranule = 3;
        private const int BytesPerGranule = SectorsPerGranule * SectorSize;
        private const int DirectoryTrack = 17;
        private const int DirectorySectors = 18;
        private const int EntriesPerSector = 5;
        private const int EntrySize = 48;
        private const int DirectoryEntries = 80;
        private const int ExtentsPerEntry = 13;
        private const int MaxExtentGranules = 31;

        private const int DmkHeaderSize = 16;
        private const int DmkTrackLength = 0x1900;
        private const int DmkFirstIdam = 0xAF;
        private const int DmkIdamSpacing = 0x156;
        private const int DmkDataMarkOffset = 0x2C;
        private const int DmkTrackFillEnd = 0xAC;

        private static readonly int[] PhysicalSectors =
        {
            1, 4, 7, 10, 13, 16, 2, 5, 8, 11, 14, 17, 3, 6, 9, 12, 15, 18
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
            public int Locator = -1;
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
                    "TRSDOS 1.3 supports a flat 8.3 directory, 80 entries and 233 data granules");

            DiskName = SanitizeGatText(
                Fs.GetFilesystemOption("trsdos", "name", "NYAIMAGE") ?? "NYAIMAGE", 8, true);
            DiskDate = SanitizeGatText(
                Fs.GetFilesystemOption("trsdos", "date", "01/01/80") ?? "01/01/80", 8, false);

            var Raw = new byte[(long)Tracks * SectorsPerTrack * SectorSize];
            Raw[0] = 0xFE;
            Raw[1] = (byte)DirectoryTrack;
            Raw[2] = 0xC9;
            WriteFileData(Raw, Items);
            WriteDirectory(Raw, Items);
            FsData = WrapDmk(Raw);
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
                if (IsReserved(Full))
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
                if (Item.Extents.Count > ExtentsPerEntry)
                    return false;
            }

            if (Collected.Count > DirectoryEntries)
                return false;

            int Next = 0;
            foreach (var Item in Collected)
                Item.Locator = Next++;

            Items = Collected;
            return true;
        }

        private static bool IsReserved(string Full)
        {
            if ((Full == "BOOT.SYS") || (Full == "DIR.SYS"))
                return true;
            if (Full.StartsWith("SYS", StringComparison.Ordinal) &&
                Full.EndsWith(".SYS", StringComparison.Ordinal) &&
                (Full.Length >= 8) && (Full.Length <= 9))
            {
                string Digits = Full.Substring(3, Full.Length - 7);
                int Number;
                if (Int32.TryParse(Digits, out Number) && (Number >= 0) && (Number <= 14))
                    return true;
            }
            return false;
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

        private static void AddExtents(List<Extent> Extents, int Start, int Count)
        {
            int Done = 0;
            while (Done < Count)
            {
                int Granule = Start + Done;
                int Length = Math.Min(MaxExtentGranules, Count - Done);
                Extents.Add(new Extent(Granule / GranulesPerTrack,
                    Granule % GranulesPerTrack, Length));
                Done += Length;
            }
        }

        private static void WriteFileData(byte[] Raw, List<Item> Items)
        {
            foreach (var Item in Items)
            {
                int Written = 0;
                foreach (var Extent in Item.Extents)
                {
                    int Linear = Extent.Cylinder * GranulesPerTrack + Extent.GranuleOffset;
                    for (int Granule = 0; Granule < Extent.GranuleCount; Granule++)
                    {
                        int Index = Linear + Granule;
                        int Track = Index / GranulesPerTrack;
                        int GranuleInTrack = Index % GranulesPerTrack;
                        for (int InGranule = 0; InGranule < SectorsPerGranule; InGranule++)
                        {
                            int Sector = GranuleInTrack * SectorsPerGranule + InGranule;
                            int Offset = ((Track * SectorsPerTrack) + Sector) * SectorSize;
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
            WriteHit(Directory, Items);

            foreach (var Item in Items)
            {
                var Entry = EncodeEntry(Item);
                int Sector = 2 + Item.Locator / EntriesPerSector;
                int Offset = Sector * SectorSize +
                    (Item.Locator % EntriesPerSector) * EntrySize;
                Array.Copy(Entry, 0, Directory, Offset, EntrySize);
            }

            int DirectoryOffset = DirectoryTrack * SectorsPerTrack * SectorSize;
            Array.Copy(Directory, 0, Raw, DirectoryOffset, Directory.Length);
        }

        private void WriteGat(byte[] Directory, List<Item> Items)
        {
            Directory[0] |= 0x01; // boot granule
            for (int Granule = 0; Granule < GranulesPerTrack; Granule++)
                Directory[DirectoryTrack] |= (byte)(1 << Granule);

            foreach (var Item in Items)
                foreach (var Extent in Item.Extents)
                {
                    int Linear = Extent.Cylinder * GranulesPerTrack + Extent.GranuleOffset;
                    for (int Granule = 0; Granule < Extent.GranuleCount; Granule++)
                    {
                        int Index = Linear + Granule;
                        Directory[Index / GranulesPerTrack] |=
                            (byte)(1 << (Index % GranulesPerTrack));
                    }
                }

            Directory[0xCB] = 0x00;
            Directory[0xCC] = 0x00;
            Directory[0xCD] = 0xD3;
            Directory[0xCE] = 0x8F;
            Directory[0xCF] = 0x52; // TRSDOS 1.3 blank master password hash

            Array.Copy(Encoding.ASCII.GetBytes(DiskName), 0, Directory, 0xD0, 8);
            Array.Copy(Encoding.ASCII.GetBytes(DiskDate), 0, Directory, 0xD8, 8);
        }

        private static void WriteHit(byte[] Directory, List<Item> Items)
        {
            int HitOffset = SectorSize;
            for (int I = 0xE0; I < 0x100; I++)
                Directory[HitOffset + I] = 0xFF;

            foreach (var Item in Items)
            {
                var Name = new byte[11];
                for (int I = 0; I < 8; I++)
                    Name[I] = (byte)(I < Item.Base.Length ? Item.Base[I] : ' ');
                for (int I = 0; I < 3; I++)
                    Name[8 + I] = (byte)(I < Item.Ext.Length ? Item.Ext[I] : ' ');

                Directory[HitOffset + Item.Locator] = TrsDosReader.HashName(Name);
            }
        }

        private static byte[] EncodeEntry(Item Item)
        {
            var Entry = new byte[EntrySize];
            Entry[0] = (byte)(0x10 | (Item.ReadOnly ? 0x05 : 0x00));
            Entry[3] = (byte)(Item.Content.Length % SectorSize);
            for (int I = 0; I < 8; I++)
                Entry[5 + I] = (byte)(I < Item.Base.Length ? Item.Base[I] : ' ');
            for (int I = 0; I < 3; I++)
                Entry[13 + I] = (byte)(I < Item.Ext.Length ? Item.Ext[I] : ' ');
            Entry[16] = 0xEF;
            Entry[17] = 0x5C;
            Entry[18] = 0xEF;
            Entry[19] = 0x5C;
            int Sectors = Item.Content.Length / SectorSize;
            Entry[20] = (byte)(Sectors & 0xFF);
            Entry[21] = (byte)((Sectors >> 8) & 0xFF);
            for (int I = 22; I < EntrySize; I++)
                Entry[I] = 0xFF;

            for (int I = 0; I < Item.Extents.Count; I++)
            {
                var Extent = Item.Extents[I];
                Entry[22 + I * 2] = (byte)Extent.Cylinder;
                Entry[22 + I * 2 + 1] = (byte)(((Extent.GranuleOffset & 0x07) << 5) |
                    (Extent.GranuleCount & 0x1F));
            }
            return Entry;
        }

        private static byte[] GetContent(FilesystemItem Item)
        {
            if (Item is File File)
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

        private static byte[] WrapDmk(byte[] Raw)
        {
            var Result = new byte[DmkHeaderSize + Tracks * DmkTrackLength];
            Result[0] = 0;
            Result[1] = (byte)Tracks;
            Result[2] = (byte)(DmkTrackLength & 0xFF);
            Result[3] = (byte)((DmkTrackLength >> 8) & 0xFF);
            Result[4] = 0x10; // double density
            Result[5] = 0;

            for (int Track = 0; Track < Tracks; Track++)
            {
                int Base = DmkHeaderSize + Track * DmkTrackLength;
                for (int Offset = 0x80; Offset < DmkTrackFillEnd; Offset++)
                    Result[Base + Offset] = 0x4E;

                for (int Slot = 0; Slot < SectorsPerTrack; Slot++)
                {
                    int SectorId = PhysicalSectors[Slot];
                    int Sector = SectorId - 1;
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
                    Result[Base + Idam + 3] = (byte)SectorId;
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
