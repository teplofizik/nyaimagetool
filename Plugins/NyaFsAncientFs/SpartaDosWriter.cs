using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Text;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh SpartaDOS / BW-DOS ATR image from a filesystem tree.
    /// Supports 128/256/512-byte sectors, nested directories, sector maps,
    /// free-sector bitmap and sparse files (sector 0 holes).
    /// </summary>
    public sealed class SpartaDosWriter : Writer
    {
        private const int HeaderSize = 16;
        private const int EntrySize = 23;

        public int SectorSize = 128;
        public int TotalSectors = 720;
        public byte Version = 0x20;
        public string VolumeName = "SPARTA";
        public SparsePolicy SparseFiles = SparsePolicy.Auto;

        private byte[] FsData;

        private sealed class WNode
        {
            public string RawName;
            public byte[] Name8;
            public byte[] Ext3;
            public bool IsDirectory;
            public bool Locked;
            public DateTime Modified;
            public byte[] Content;
            public readonly List<FileRange> FileRanges = new List<FileRange>();
            public readonly List<WNode> Children = new List<WNode>();
            public int ContentLength;
            public readonly List<uint> MapSectors = new List<uint>();
            public readonly List<uint> DataSectors = new List<uint>();
        }

        private sealed class LayoutState
        {
            public byte[] Image;
            public bool[] Used;
            public uint NextSector;
            public int RootMap;
            public int BitmapCount;
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private int PerMap => (SectorSize - 4) / 2;

        private static int AlignUp(int Value, int Align) =>
            ((Value + Align - 1) / Align) * Align;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            try
            {
                if (Fs == null) return false;
                if ((Fs.Fs == null) || (Fs.Fs.Root == null)) return false;
                if ((SectorSize != 128) && (SectorSize != 256) && (SectorSize != 512)) return false;
                if ((TotalSectors < 16) || (TotalSectors > 65535)) return false;
                string Error;
                var Root = BuildNodeTree(Fs.Fs.Root, out Error);
                return (Root != null) && (Error == null);
            }
            catch
            {
                return false;
            }
        }

        private static string LeafName(FilesystemItem Item) =>
            Item.ShortFilename ?? Item.Filename ?? "";

        private static bool IsLocked(uint Mode) => (Mode & 0x92) == 0;

        private static void EncodeName(string Raw, out byte[] Name8, out byte[] Ext3, out string Error)
        {
            Error = null;
            Name8 = new byte[8];
            Ext3 = new byte[3];
            Array.Fill(Name8, (byte)' ');
            Array.Fill(Ext3, (byte)' ');

            string Name = Raw ?? "";
            int Slash = Math.Max(Name.LastIndexOf('/'), Name.LastIndexOf('\\'));
            if (Slash >= 0)
                Name = Name.Substring(Slash + 1);
            if (Name.Length == 0)
            {
                Error = "empty SpartaDOS filename";
                return;
            }
            if (Name == "." || Name == "..")
            {
                Error = "invalid SpartaDOS filename '" + Raw + "'";
                return;
            }

            string Base = Name;
            string Ext = "";
            int Dot = Name.LastIndexOf('.');
            if (Dot >= 0)
            {
                Base = Name.Substring(0, Dot);
                Ext = Name.Substring(Dot + 1);
            }
            if ((Base.Length == 0) || (Base.Length > 8) || (Ext.Length > 3))
            {
                Error = "SpartaDOS filename does not fit 8.3: '" + Raw + "'";
                return;
            }

            byte EncodeChar(char C)
            {
                char U = System.Char.ToUpperInvariant(C);
                if (((U >= 'A') && (U <= 'Z')) || ((U >= '0') && (U <= '9')) ||
                    (U == '_') || (U == '-') || (U == '$'))
                    return (byte)U;
                return (byte)'_';
            }

            for (int I = 0; I < Base.Length; I++)
                Name8[I] = EncodeChar(Base[I]);
            for (int I = 0; I < Ext.Length; I++)
                Ext3[I] = EncodeChar(Ext[I]);
        }

        private WNode BuildNodeTree(Dir Root, out string Error)
        {
            Error = null;
            var RootNode = new WNode
            {
                RawName = "MAIN",
                IsDirectory = true,
                Locked = false,
                Modified = Root.Modified
            };
            EncodeName("MAIN", out RootNode.Name8, out RootNode.Ext3, out Error);
            if (Error != null)
                return null;
            if (!FillDirectory(Root, RootNode, ref Error))
                return null;
            return RootNode;
        }

        private bool FillDirectory(Dir Dir, WNode Target, ref string Error)
        {
            var Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var Item in Dir.Items)
            {
                if ((Item.ItemType != FilesystemItemType.Directory) &&
                    (Item.ItemType != FilesystemItemType.File))
                {
                    Error = "SpartaDOS supports only files and directories";
                    return false;
                }

                var Child = new WNode
                {
                    RawName = LeafName(Item),
                    IsDirectory = Item.ItemType == FilesystemItemType.Directory,
                    Locked = IsLocked(Item.Mode),
                    Modified = Item.Modified,
                    Content = Item is FFile File ? (File.Content ?? Array.Empty<byte>()) : null
                };
                if (Child.IsDirectory && (Child.Content != null))
                    Child.Content = null;
                if (Item is FFile FF)
                {
                    for (int I = 0; I < FF.FileRanges.Count; I++)
                        Child.FileRanges.Add(FF.FileRanges[I]);
                }

                EncodeName(Child.RawName, out Child.Name8, out Child.Ext3, out Error);
                if (Error != null)
                    return false;

                string Key = Encoding.ASCII.GetString(Child.Name8) + "." + Encoding.ASCII.GetString(Child.Ext3);
                if (!Seen.Add(Key))
                {
                    Error = "duplicate SpartaDOS name '" + Child.RawName + "'";
                    return false;
                }

                if (!Child.IsDirectory)
                {
                    long Len = Child.Content.LongLength;
                    if (Len > 0xFFFFFF)
                    {
                        Error = "SpartaDOS file is larger than 16 MiB: '" + Child.RawName + "'";
                        return false;
                    }
                }
                else if (!FillDirectory((Dir)Item, Child, ref Error))
                {
                    return false;
                }

                Target.Children.Add(Child);
            }
            return true;
        }

        private int DirectoryLength(WNode Dir) => EntrySize * (1 + Dir.Children.Count);

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (Fs == null)
                throw new ArgumentNullException(nameof(Fs));
            if ((SectorSize != 128) && (SectorSize != 256) && (SectorSize != 512))
                throw new InvalidOperationException("SpartaDOS: unsupported sector size " + SectorSize);
            if ((SectorSize == 512) && (Version == 0x20))
                Version = 0x21;

            string Error;
            WNode Root = BuildNodeTree(Fs.Fs.Root, out Error);
            if (Root == null)
                throw new InvalidOperationException(Error ?? "Invalid SpartaDOS tree");

            int BitsPerBitmapSector = SectorSize * 8;
            int BitmapCount = (TotalSectors + 1 + BitsPerBitmapSector - 1) / BitsPerBitmapSector;
            int BitmapFirst = 4;
            int RootMap = BitmapFirst + BitmapCount;
            if (RootMap >= TotalSectors)
                throw new InvalidOperationException("SpartaDOS image is too small for its bitmap and root directory");

            var State = new LayoutState
            {
                Image = new byte[ImageLength(TotalSectors)],
                Used = new bool[TotalSectors + 1],
                RootMap = RootMap,
                BitmapCount = BitmapCount,
                NextSector = (uint)(RootMap + 1)
            };

            for (int N = 1; N <= 3; N++)
                State.Used[N] = true;
            for (int N = BitmapFirst; N <= RootMap; N++)
                State.Used[N] = true;

            LayoutDirectory(Root, true, 0, State);
            if (State.NextSector > TotalSectors + 1)
                throw new InvalidOperationException("SpartaDOS image is full");

            int FreeSectors = 0;
            for (int N = 1; N <= TotalSectors; N++)
                if (!State.Used[N])
                    FreeSectors++;

            // ATR header: magic, paragraph count low/high, sector size.
            byte[] Image = State.Image;
            Image[0] = 0x96;
            Image[1] = 0x02;
            uint Paragraphs = (uint)((Image.Length - HeaderSize) / 16);
            Image[2] = (byte)(Paragraphs & 0xFF);
            Image[3] = (byte)((Paragraphs >> 8) & 0xFF);
            Image[4] = (byte)(SectorSize & 0xFF);
            Image[5] = (byte)((SectorSize >> 8) & 0xFF);
            Image[6] = (byte)((Paragraphs >> 16) & 0xFF);
            Image[7] = (byte)((Paragraphs >> 24) & 0xFF);

            // Boot sector 1.
            var Boot = new byte[SectorSize];
            Boot[0] = 0x00; Boot[1] = 0x03; Boot[2] = 0x00; Boot[3] = 0x30;
            Boot[4] = 0xE0; Boot[5] = 0x07; Boot[6] = 0x4C; Boot[7] = 0x80; Boot[8] = 0x06;
            Boot[0x09] = (byte)(RootMap & 0xFF);
            Boot[0x0A] = (byte)((RootMap >> 8) & 0xFF);
            Boot[0x0B] = (byte)(TotalSectors & 0xFF);
            Boot[0x0C] = (byte)((TotalSectors >> 8) & 0xFF);
            Boot[0x0D] = (byte)(FreeSectors & 0xFF);
            Boot[0x0E] = (byte)((FreeSectors >> 8) & 0xFF);
            Boot[0x0F] = (byte)BitmapCount;
            Boot[0x10] = (byte)(BitmapFirst & 0xFF);
            Boot[0x11] = (byte)((BitmapFirst >> 8) & 0xFF);
            int FirstFree = RootMap + 1;
            Boot[0x12] = (byte)(FirstFree & 0xFF);
            Boot[0x13] = (byte)((FirstFree >> 8) & 0xFF);
            Boot[0x14] = (byte)(FirstFree & 0xFF);
            Boot[0x15] = (byte)((FirstFree >> 8) & 0xFF);

            byte[] Vol = new byte[8];
            Array.Fill(Vol, (byte)' ');
            string VName = VolumeName ?? "";
            for (int I = 0; I < Math.Min(8, VName.Length); I++)
            {
                char C = VName[I];
                Vol[I] = (C >= 0x20 && C <= 0x7E) ? (byte)System.Char.ToUpperInvariant(C) : (byte)' ';
            }
            Array.Copy(Vol, 0, Boot, 0x16, 8);
            Boot[0x1E] = TotalSectors > 720 ? (byte)80 : (byte)40;
            Boot[0x1F] = (byte)(SectorSize == 128 ? 0x80 : (SectorSize == 256 ? 0x00 : 0x01));
            Boot[0x20] = Version;
            WriteSector(State, 1, Boot);

            // Free-sector bitmap: bit set = free.
            var Bitmap = new byte[BitmapCount * SectorSize];
            for (int N = 1; N <= TotalSectors; N++)
            {
                if (State.Used[N])
                    continue;
                Bitmap[N / 8] |= (byte)(0x80 >> (N % 8));
            }
            for (int I = 0; I < BitmapCount; I++)
            {
                var Part = new byte[SectorSize];
                Array.Copy(Bitmap, I * SectorSize, Part, 0, SectorSize);
                WriteSector(State, (uint)(BitmapFirst + I), Part);
            }

            FsData = Image;
        }

        private uint AllocateSector(LayoutState State)
        {
            if (State.NextSector > TotalSectors)
                throw new InvalidOperationException("SpartaDOS image is full");
            uint Sector = State.NextSector++;
            State.Used[Sector] = true;
            return Sector;
        }

        private bool PackedBoot => SectorSize == 256;

        private int ImageLength(int Sectors) =>
            HeaderSize + (PackedBoot
                ? 3 * 128 + (Sectors - 3) * SectorSize
                : Sectors * SectorSize);

        private int SectorOffset(int Sector)
        {
            if (PackedBoot)
            {
                if (Sector <= 3)
                    return HeaderSize + (Sector - 1) * 128;
                return HeaderSize + 3 * 128 + (Sector - 4) * SectorSize;
            }
            return HeaderSize + (Sector - 1) * SectorSize;
        }

        private void WriteSector(LayoutState State, uint Sector, byte[] Buffer)
        {
            if ((Sector < 1) || (Sector > TotalSectors))
                throw new InvalidOperationException("SpartaDOS sector out of range");
            int Offset = SectorOffset((int)Sector);
            int SlotSize = (PackedBoot && (Sector <= 3)) ? 128 : SectorSize;
            int CopySize = Math.Min(SlotSize, Buffer.Length);
            if ((Offset < 0) || (Offset + CopySize > State.Image.Length))
                throw new InvalidOperationException("SpartaDOS sector outside image");
            Array.Clear(State.Image, Offset, SlotSize);
            Array.Copy(Buffer, 0, State.Image, Offset, CopySize);
        }

        private void WriteMapSectors(LayoutState State, List<uint> Maps, List<uint> DataSectors)
        {
            for (int M = 0; M < Maps.Count; M++)
            {
                var Buf = new byte[SectorSize];
                uint Next = (M + 1 < Maps.Count) ? Maps[M + 1] : 0;
                uint Prev = (M > 0) ? Maps[M - 1] : 0;
                WriteU16(Buf, 0, Next);
                WriteU16(Buf, 2, Prev);
                int Start = M * PerMap;
                for (int I = 0; (I < PerMap) && (Start + I < DataSectors.Count); I++)
                    WriteU16(Buf, 4 + I * 2, DataSectors[Start + I]);
                WriteSector(State, Maps[M], Buf);
            }
        }

        private void WriteDataSectors(LayoutState State, List<uint> Sectors, byte[] Content)
        {
            for (int I = 0; I < Sectors.Count; I++)
            {
                var Buf = new byte[SectorSize];
                int Off = I * SectorSize;
                if (Off < Content.Length)
                    Array.Copy(Content, Off, Buf, 0, Math.Min(SectorSize, Content.Length - Off));
                WriteSector(State, Sectors[I], Buf);
            }
        }

        private static void WriteU16(byte[] Buf, int Offset, uint Value)
        {
            Buf[Offset] = (byte)(Value & 0xFF);
            Buf[Offset + 1] = (byte)((Value >> 8) & 0xFF);
        }

        private static void WriteU24(byte[] Buf, int Offset, uint Value)
        {
            Buf[Offset] = (byte)(Value & 0xFF);
            Buf[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            Buf[Offset + 2] = (byte)((Value >> 16) & 0xFF);
        }

        private static void WriteTimestamp(byte[] Buf, int Offset, DateTime When)
        {
            if ((When.Year < 1980) || (When.Year > 2079))
            {
                for (int I = 0; I < 6; I++)
                    Buf[Offset + I] = 0;
                return;
            }
            Buf[Offset + 0] = (byte)When.Day;
            Buf[Offset + 1] = (byte)When.Month;
            Buf[Offset + 2] = (byte)(When.Year % 100);
            Buf[Offset + 3] = (byte)When.Hour;
            Buf[Offset + 4] = (byte)When.Minute;
            Buf[Offset + 5] = (byte)When.Second;
        }

        private static void WriteEntry(byte[] Buf, int Offset, byte Status, uint Map, uint Size,
            byte[] Name8, byte[] Ext3, DateTime When)
        {
            Buf[Offset] = Status;
            WriteU16(Buf, Offset + 1, Map);
            WriteU24(Buf, Offset + 3, Size);
            Array.Copy(Name8, 0, Buf, Offset + 6, 8);
            Array.Copy(Ext3, 0, Buf, Offset + 14, 3);
            WriteTimestamp(Buf, Offset + 17, When);
        }

        private void LayoutFile(WNode File, LayoutState State)
        {
            byte[] Content = File.Content ?? Array.Empty<byte>();
            int Wanted = (Content.Length + SectorSize - 1) / SectorSize;
            int MapCount = Math.Max(1, (Wanted + PerMap - 1) / PerMap);

            File.MapSectors.Clear();
            for (int I = 0; I < MapCount; I++)
                File.MapSectors.Add(AllocateSector(State));

            FileRangeKind[] Kinds = FileRangeUtil.BuildBlockKinds(Content, Content.Length,
                SectorSize, File.FileRanges, SparseFiles);
            File.DataSectors.Clear();
            for (int I = 0; I < Wanted; I++)
            {
                FileRangeKind Kind = ((Kinds != null) && (I < Kinds.Length))
                    ? Kinds[I] : FileRangeKind.Data;
                if (Kind != FileRangeKind.Data)
                {
                    // SpartaDOS has no unwritten flag: both Hole and Unwritten are
                    // represented by a zero data-sector number (reads as zeros).
                    File.DataSectors.Add(0);
                    continue;
                }
                uint Sector = AllocateSector(State);
                File.DataSectors.Add(Sector);
                var Buf = new byte[SectorSize];
                int Off = I * SectorSize;
                if (Off < Content.Length)
                    Array.Copy(Content, Off, Buf, 0, Math.Min(SectorSize, Content.Length - Off));
                WriteSector(State, Sector, Buf);
            }

            WriteMapSectors(State, File.MapSectors, File.DataSectors);
        }

        private void LayoutDirectory(WNode Dir, bool IsRoot, uint ParentMap, LayoutState State)
        {
            int Length = DirectoryLength(Dir);
            Dir.ContentLength = Length;
            int DataCount = Math.Max(1, (Length + SectorSize - 1) / SectorSize);
            int MapCount = Math.Max(1, (DataCount + PerMap - 1) / PerMap);

            Dir.MapSectors.Clear();
            if (IsRoot)
            {
                Dir.MapSectors.Add((uint)State.RootMap);
                for (int I = 1; I < MapCount; I++)
                    Dir.MapSectors.Add(AllocateSector(State));
            }
            else
            {
                for (int I = 0; I < MapCount; I++)
                    Dir.MapSectors.Add(AllocateSector(State));
            }

            Dir.DataSectors.Clear();
            for (int I = 0; I < DataCount; I++)
                Dir.DataSectors.Add(AllocateSector(State));

            foreach (WNode Child in Dir.Children)
            {
                if (Child.IsDirectory)
                    LayoutDirectory(Child, false, Dir.MapSectors[0], State);
                else
                    LayoutFile(Child, State);
            }

            var Content = new byte[DataCount * SectorSize];
            byte HeaderStatus = (byte)(0x28 | (Dir.Locked ? 1 : 0));
            WriteEntry(Content, 0, HeaderStatus, IsRoot ? 0u : ParentMap, (uint)Length,
                Dir.Name8, Dir.Ext3, Dir.Modified);

            int Pos = EntrySize;
            foreach (WNode Child in Dir.Children)
            {
                byte Status = (byte)((Child.IsDirectory ? 0x28 : 0x08) | (Child.Locked ? 1 : 0));
                uint Size = Child.IsDirectory ? (uint)DirectoryLength(Child) : (uint)(Child.Content?.Length ?? 0);
                WriteEntry(Content, Pos, Status, Child.MapSectors[0], Size,
                    Child.Name8, Child.Ext3, Child.Modified);
                Pos += EntrySize;
            }

            WriteDataSectors(State, Dir.DataSectors, Content);
            WriteMapSectors(State, Dir.MapSectors, Dir.DataSectors);
        }
    }
}
