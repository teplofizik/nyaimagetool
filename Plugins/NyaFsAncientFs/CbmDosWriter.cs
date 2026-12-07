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
    /// Builds a fresh Commodore DOS image: .d64 (1541, 35 tracks), .d71
    /// (1571, 70 logical tracks) or .d81 (1581, 80 tracks of 40 sectors).
    ///
    /// Files are stored as 256-byte sectors: bytes 0/1 of each sector link to
    /// the next block, the remaining 254 bytes carry data.  CBM DOS is flat,
    /// so the NyaFS root must not contain directories.
    /// </summary>
    public sealed class CbmDosWriter : Writer
    {
        private const int SectorSize = 256;
        private const int DataPerSector = 254;
        private const int EntriesPerSector = 8;
        private const int D64DirectoryTrack = 18;
        private const int D71SecondBamTrack = 53;
        private const int D81DirectoryTrack = 40;

        private const long D64Size = 174848;
        private const long D71Size = 349696;
        private const long D81Size = 819200;

        private enum Geometry
        {
            D64,
            D71,
            D81
        }

        private sealed class Entry
        {
            public string Name;
            public byte FileType;
            public bool Locked;
            public byte[] Content;
            public int FirstTrack;
            public int FirstSector;
            public int Blocks;
        }

        private byte[] FsData;
        private Geometry Type;
        private int[] SectorCounts;
        private int Tracks;
        private int DirectoryTrack;
        private int DirectoryStartSector;
        private bool[,] Used;
        private List<int>[] Orders;
        private int CursorTrack;
        private int CursorIndex;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            foreach (var Item in Fs.Fs.Root.Items)
            {
                if ((Item.ItemType != FilesystemItemType.File) &&
                    (Item.ItemType != FilesystemItemType.SymLink))
                    return false;

                string Name = Item.ShortFilename;
                if (String.IsNullOrEmpty(Name) || (Name.Length > 16))
                    return false;
                foreach (char C in Name)
                    if ((C < 0x20) || (C > 0x7E) || (C == '/') || (C == '\\'))
                        return false;
            }
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "Commodore DOS supports a flat directory and file names up to 16 PETSCII characters");

            Type = GetGeometry(Fs);
            SectorCounts = BuildCounts(Type);
            Tracks = SectorCounts.Length;
            DirectoryTrack = (Type == Geometry.D81) ? D81DirectoryTrack : D64DirectoryTrack;
            DirectoryStartSector = (Type == Geometry.D81) ? 3 : 1;
            FsData = new byte[TotalSize(Type)];

            string DiskName = Fs.GetFilesystemOption("cbm", "name", "NYAFS") ?? "";
            if (DiskName.Length > 16)
                throw new InvalidOperationException("CBM disk name is limited to 16 characters");
            string DiskId = Fs.GetFilesystemOption("cbm", "id", "00") ?? "";
            if (DiskId.Length == 0)
                DiskId = "00";
            if (DiskId.Length > 2)
                throw new InvalidOperationException("CBM disk id is limited to 2 characters");
            while (DiskId.Length < 2)
                DiskId += " ";
            byte FileType = GetFileType(Fs);

            var Entries = new List<Entry>();
            foreach (var Item in Fs.Fs.Root.Items)
                Entries.Add(CreateEntry(Item, FileType));

            Used = new bool[Tracks + 1, 40];
            Orders = new List<int>[Tracks + 1];
            CursorTrack = 1;
            CursorIndex = 0;

            ReserveSystemBlocks();

            int CurrentSector = DirectoryStartSector;
            FsData[Offset(DirectoryTrack, CurrentSector) + 0] = 0;
            FsData[Offset(DirectoryTrack, CurrentSector) + 1] = 0xFF;

            var DirectorySectors = new List<int> { CurrentSector };
            int NeededSectors = (Entries.Count + EntriesPerSector - 1) / EntriesPerSector;
            while (DirectorySectors.Count < NeededSectors)
            {
                int Next = AllocateDirectorySector(CurrentSector);
                int Previous = Offset(DirectoryTrack, CurrentSector);
                FsData[Previous + 0] = (byte)DirectoryTrack;
                FsData[Previous + 1] = (byte)Next;

                int Block = Offset(DirectoryTrack, Next);
                FsData[Block + 0] = 0;
                FsData[Block + 1] = 0xFF;
                CurrentSector = Next;
                DirectorySectors.Add(Next);
            }

            foreach (var Entry in Entries)
                WriteFile(Entry);

            for (int I = 0; I < Entries.Count; I++)
                WriteDirectoryEntry(DirectorySectors[I / EntriesPerSector], I % EntriesPerSector, Entries[I]);

            WriteBam(DiskName, DiskId);
        }

        private static int TotalSize(Geometry Type) => (int)((Type == Geometry.D64) ? D64Size :
            (Type == Geometry.D71) ? D71Size : D81Size);

        private static Geometry GetGeometry(LinuxFilesystem Fs)
        {
            long Size = Fs.FsSize;
            if (Size == D64Size)
                return Geometry.D64;
            if (Size == D71Size)
                return Geometry.D71;
            if (Size == D81Size)
                return Geometry.D81;

            string Text = Fs.GetFilesystemOption("cbm", "geometry", "d64") ?? "d64";
            switch (Text.ToLowerInvariant())
            {
                case "d64":
                case "1541":
                    return Geometry.D64;
                case "d71":
                case "1571":
                    return Geometry.D71;
                case "d81":
                case "1581":
                    return Geometry.D81;
                default:
                    throw new InvalidOperationException("Unknown CBM geometry: " + Text);
            }
        }

        private static byte GetFileType(LinuxFilesystem Fs)
        {
            string Text = Fs.GetFilesystemOption("cbm", "filetype", "PRG") ?? "PRG";
            switch (Text.ToUpperInvariant())
            {
                case "SEQ": return 0x01;
                case "PRG": return 0x02;
                case "USR": return 0x03;
                case "REL": return 0x04;
                default:
                    throw new InvalidOperationException("Unknown CBM file type: " + Text);
            }
        }

        private static Entry CreateEntry(FilesystemItem Item, byte FileType)
        {
            byte[] Content;
            if (Item is File File)
                Content = File.Content ?? Array.Empty<byte>();
            else if (Item is SymLink Link)
                Content = Encoding.ASCII.GetBytes(Link.Target ?? "");
            else
                throw new InvalidOperationException("Unsupported CBM item: " + Item.ItemType);

            return new Entry
            {
                Name = Item.ShortFilename,
                FileType = FileType,
                Locked = (Item.Mode & 0x92) == 0,
                Content = Content
            };
        }

        private static int[] BuildCounts(Geometry Type)
        {
            if (Type == Geometry.D81)
            {
                var Result = new int[80];
                for (int I = 0; I < Result.Length; I++)
                    Result[I] = 40;
                return Result;
            }

            int Count = (Type == Geometry.D71) ? 70 : 35;
            var Zones = new int[Count];
            for (int Track = 1; Track <= Count; Track++)
            {
                int Zone = ((Track - 1) % 35) + 1;
                Zones[Track - 1] = (Zone <= 17) ? 21 : (Zone <= 24) ? 19 : (Zone <= 30) ? 18 : 17;
            }
            return Zones;
        }

        private void ReserveSystemBlocks()
        {
            Used[DirectoryTrack, 0] = true;
            Used[DirectoryTrack, DirectoryStartSector] = true;

            if (Type == Geometry.D71)
            {
                // cc1541 reserves the whole second-side BAM track by default.
                for (int Sector = 0; Sector < SectorCounts[D71SecondBamTrack - 1]; Sector++)
                    Used[D71SecondBamTrack, Sector] = true;
            }
            else if (Type == Geometry.D81)
            {
                Used[DirectoryTrack, 1] = true;
                Used[DirectoryTrack, 2] = true;
            }
        }

        private void WriteDirectoryEntry(int DirectorySector, int Slot, Entry Entry)
        {
            int Position = Offset(DirectoryTrack, DirectorySector) + 2 + Slot * 32;

            FsData[Position + 0] = (byte)((byte)0x80 | (Entry.Locked ? 0x40 : 0) | Entry.FileType);
            FsData[Position + 1] = (byte)Entry.FirstTrack;
            FsData[Position + 2] = (byte)Entry.FirstSector;
            WritePetscii(Position + 3, 16, Entry.Name, 0xA0);
            FsData[Position + 28] = (byte)(Entry.Blocks & 0xFF);
            FsData[Position + 29] = (byte)((Entry.Blocks >> 8) & 0xFF);
        }

        private int AllocateDirectorySector(int LastSector)
        {
            int Sectors = SectorCounts[DirectoryTrack - 1];
            for (int Step = 1; Step < Sectors; Step++)
            {
                int Candidate = (LastSector + Step * 3) % Sectors;
                if (!Used[DirectoryTrack, Candidate])
                {
                    Used[DirectoryTrack, Candidate] = true;
                    return Candidate;
                }
            }

            throw new InvalidOperationException("CBM directory track is full");
        }

        private void WriteFile(Entry Entry)
        {
            if (Entry.Content.Length == 0)
            {
                Entry.FirstTrack = 0;
                Entry.FirstSector = 0;
                Entry.Blocks = 0;
                return;
            }

            int Blocks = (Entry.Content.Length + DataPerSector - 1) / DataPerSector;
            var Allocated = new (int Track, int Sector)[Blocks];
            for (int I = 0; I < Blocks; I++)
                Allocated[I] = Allocate();

            Entry.FirstTrack = Allocated[0].Track;
            Entry.FirstSector = Allocated[0].Sector;
            Entry.Blocks = Blocks;

            for (int I = 0; I < Blocks; I++)
            {
                int Position = Offset(Allocated[I].Track, Allocated[I].Sector);
                int Length = Math.Min(DataPerSector, Entry.Content.Length - I * DataPerSector);

                if (I + 1 < Blocks)
                {
                    FsData[Position + 0] = (byte)Allocated[I + 1].Track;
                    FsData[Position + 1] = (byte)Allocated[I + 1].Sector;
                }
                else
                {
                    // Last sector: byte 1 is the used byte count plus one
                    // (0xFF means the block is completely full).
                    FsData[Position + 0] = 0;
                    FsData[Position + 1] = (byte)(Length + 1);
                }

                Array.Copy(Entry.Content, I * DataPerSector, FsData, Position + 2, Length);
            }
        }

        private (int Track, int Sector) Allocate()
        {
            while (CursorTrack <= Tracks)
            {
                if (IsReservedTrack(CursorTrack))
                {
                    CursorTrack++;
                    CursorIndex = 0;
                    continue;
                }

                var Order = GetOrder(CursorTrack);
                while (CursorIndex < Order.Count)
                {
                    int Sector = Order[CursorIndex++];
                    if (!Used[CursorTrack, Sector])
                    {
                        Used[CursorTrack, Sector] = true;
                        return (CursorTrack, Sector);
                    }
                }

                CursorTrack++;
                CursorIndex = 0;
            }

            throw new InvalidOperationException("CBM image is full");
        }

        private bool IsReservedTrack(int Track) =>
            (Track == DirectoryTrack) ||
            ((Type == Geometry.D71) && (Track == D71SecondBamTrack));

        private List<int> GetOrder(int Track)
        {
            if (Orders[Track] != null)
                return Orders[Track];

            int Sectors = SectorCounts[Track - 1];
            var Result = new List<int>();
            int Step = (Type == Geometry.D81) ? 1 : 10;
            Step %= Sectors;
            if (Step == 0)
                Step = 1;

            int Cycle = Sectors / Gcd(Step, Sectors);
            int Sector = 0;
            for (int I = 0; I < Cycle; I++)
            {
                Result.Add(Sector);
                Sector = (Sector + Step) % Sectors;
            }
            for (int I = 0; I < Sectors; I++)
                if (!Result.Contains(I))
                    Result.Add(I);

            Orders[Track] = Result;
            return Result;
        }

        private static int Gcd(int A, int B)
        {
            while (B != 0)
            {
                int T = A % B;
                A = B;
                B = T;
            }
            return A;
        }

        private void WriteBam(string DiskName, string DiskId)
        {
            byte Id0 = Petscii(DiskId[0]);
            byte Id1 = Petscii(DiskId[1]);

            if (Type == Geometry.D81)
            {
                int Header = Offset(DirectoryTrack, 0);
                FsData[Header + 0] = (byte)DirectoryTrack;
                FsData[Header + 1] = 3;
                FsData[Header + 2] = 0x44;
                WritePetscii(Header + 4, 16, DiskName, 0xA0);
                FsData[Header + 0x14] = 0xA0;
                FsData[Header + 0x15] = 0xA0;
                FsData[Header + 0x16] = Id0;
                FsData[Header + 0x17] = Id1;
                FsData[Header + 0x18] = 0xA0;
                FsData[Header + 0x19] = 0x32;
                FsData[Header + 0x1A] = Petscii('A');
                FsData[Header + 0x1B] = 0xA0;
                FsData[Header + 0x1C] = 0xA0;

                int Bams = Offset(DirectoryTrack, 1);
                FsData[Bams + 0] = (byte)DirectoryTrack;
                FsData[Bams + 1] = 2;
                FsData[Bams + 2] = 0x44;
                FsData[Bams + 3] = 0xBB;
                FsData[Bams + 4] = (byte)DiskId[0];
                FsData[Bams + 5] = (byte)DiskId[1];
                FsData[Bams + 6] = 0xC0;

                int Bams2 = Offset(DirectoryTrack, 2);
                FsData[Bams2 + 0] = 0;
                FsData[Bams2 + 1] = 0xFF;
                FsData[Bams2 + 2] = 0x44;
                FsData[Bams2 + 3] = 0xBB;
                FsData[Bams2 + 4] = (byte)DiskId[0];
                FsData[Bams2 + 5] = (byte)DiskId[1];
                FsData[Bams2 + 6] = 0xC0;

                for (int Track = 1; Track <= 40; Track++)
                    WriteD81BamEntry(Bams + 10 + Track * 6, Track);
                for (int Track = 41; Track <= 80; Track++)
                    WriteD81BamEntry(Bams2 + 10 + (Track - 40) * 6, Track);
                return;
            }

            int Bam = Offset(DirectoryTrack, 0);
            FsData[Bam + 0] = (byte)DirectoryTrack;
            FsData[Bam + 1] = 1;
            FsData[Bam + 2] = 0x41;
            FsData[Bam + 3] = (Type == Geometry.D71) ? (byte)0x80 : (byte)0x00;

            for (int Track = 1; Track <= 35; Track++)
            {
                int Base = Bam + Track * 4;
                int Sectors = SectorCounts[Track - 1];
                int Free = 0;
                for (int Sector = 0; Sector < Sectors; Sector++)
                {
                    if (Used[Track, Sector])
                        continue;

                    FsData[Base + 1 + Sector / 8] |= (byte)(1 << (Sector % 8));
                    Free++;
                }
                FsData[Base + 0] = (byte)Free;
            }

            WritePetscii(Bam + 0x90, 16, DiskName, 0xA0);
            FsData[Bam + 0xA0] = 0xA0;
            FsData[Bam + 0xA1] = 0xA0;
            FsData[Bam + 0xA2] = Id0;
            FsData[Bam + 0xA3] = Id1;
            FsData[Bam + 0xA4] = 0xA0;
            FsData[Bam + 0xA5] = 0x32;
            FsData[Bam + 0xA6] = Petscii('A');
            FsData[Bam + 0xA7] = 0xA0;
            FsData[Bam + 0xA8] = 0xA0;
            FsData[Bam + 0xA9] = 0xA0;
            FsData[Bam + 0xAA] = 0xA0;

            if (Type != Geometry.D71)
                return;

            int Bam2 = Offset(D71SecondBamTrack, 0);

            for (int Track = 36; Track <= 70; Track++)
            {
                int Sectors = SectorCounts[Track - 1];
                int Base = Bam2 + (Track - 36) * 3;
                int Free = 0;
                for (int Sector = 0; Sector < Sectors; Sector++)
                {
                    if (Used[Track, Sector])
                        continue;

                    FsData[Base + Sector / 8] |= (byte)(1 << (Sector % 8));
                    Free++;
                }

                // Free counts of the second side live in the first BAM.
                FsData[Bam + 0xDD + (Track - 36)] = (byte)Free;
            }
        }

        private void WriteD81BamEntry(int Base, int Track)
        {
            int Sectors = SectorCounts[Track - 1];
            int Free = 0;
            for (int Sector = 0; Sector < Sectors; Sector++)
            {
                if (Used[Track, Sector])
                    continue;

                FsData[Base + 1 + Sector / 8] |= (byte)(1 << (Sector % 8));
                Free++;
            }
            FsData[Base] = (byte)Free;
        }

        private void WritePetscii(int Position, int Length, string Text, byte Padding)
        {
            for (int I = 0; I < Length; I++)
                FsData[Position + I] = (I < Text.Length) ? Petscii(Text[I]) : Padding;
        }

        private static byte Petscii(char C)
        {
            byte A = (byte)C;
            switch (A)
            {
                case 0x0A:
                    return 0x0D;
                case 0x5F: // '_'
                    return 0xA4;
                case 0x7E: // '~'
                    return 0xFF;
            }

            if ((A >= 0x5B) && (A < 0x5F))
                return A;
            if ((A >= 0x60) && (A <= 0x7E))
                return (byte)(A ^ 0x20);
            if ((A >= 'A') && (A <= 'Z'))
                return (byte)(A | 0x80);
            return A;
        }

        private int Offset(int Track, int Sector)
        {
            int Base = 0;
            for (int I = 0; I < Track - 1; I++)
                Base += SectorCounts[I];
            return (Base + Sector) * SectorSize;
        }
    }
}
