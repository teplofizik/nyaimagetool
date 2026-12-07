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
    /// Builds a fresh OS-9 RBF image (6809 layout, 256- or 512-byte sectors).
    ///
    /// LSN0 holds the volume descriptor, LSN1 the allocation bitmap (set bit =
    /// allocated, MSB first), the root file descriptor lives right after the
    /// bitmap and every directory is a file whose data is a list of 32-byte
    /// entries (name + FD LSN).  File descriptors store up to 48 (LSN, sector
    /// count) segments.
    /// </summary>
    public sealed class Os9RbfWriter : Writer
    {
        private const int DirEntrySize = 32;
        private const int NameLength = 29;
        private const int FdSize = 256;
        private const int SegmentOffset = 16;
        private const int SegmentCount = 48;
        private const int SegmentSize = 5;

        private sealed class Segment
        {
            public int Lsn;
            public int Sectors;
        }

        private sealed class Node
        {
            public string Name;
            public bool Directory;
            public uint Mode;
            public byte[] Content;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public int FdLsn;
            public uint FdSize;
            public readonly List<Segment> Segments = new List<Segment>();
        }

        private byte[] FsData;
        private int SectorSize;
        private int TotalSectors;
        private int Tracks;
        private int SectorsPerTrack;
        private int SectorAllocationSize;
        private int BitmapBytes;
        private int BitmapSectors;
        private int RootFdLsn;
        private bool[] Used;
        private int Cursor;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            return CheckDirectory(Fs.Fs.Root, true);
        }

        private static bool CheckDirectory(Dir Directory, bool Root)
        {
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Directory.Items)
            {
                if (Item is Dir Child)
                {
                    if (!IsValidName(Child.ShortFilename))
                        return false;
                    if (!Names.Add(Child.ShortFilename))
                        return false;
                    if (!CheckDirectory(Child, false))
                        return false;
                }
                else if ((Item is File) || (Item is SymLink))
                {
                    if (!IsValidName(Item.ShortFilename))
                        return false;
                    if (!Names.Add(Item.ShortFilename))
                        return false;
                }
                else
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsValidName(string Name)
        {
            if (String.IsNullOrEmpty(Name) || (Name.Length > NameLength))
                return false;
            foreach (char C in Name)
                if ((C < 0x20) || (C > 0x7E) || (C == '/') || (C == '\\'))
                    return false;
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!CheckFilesystem(Fs))
                throw new InvalidOperationException(
                    "OS-9 RBF file names are limited to 29 printable characters and must be unique");

            GetGeometry(Fs, out Tracks, out SectorsPerTrack, out SectorSize);
            TotalSectors = Tracks * SectorsPerTrack;
            if ((TotalSectors < 4) || (TotalSectors > 0xFFFFFF))
                throw new InvalidOperationException("Invalid OS-9 RBF disk size");

            SectorAllocationSize = GetIntOption(Fs, "os9", "sas", 8);
            if ((SectorAllocationSize < 1) || (SectorAllocationSize > 255))
                throw new InvalidOperationException("OS-9 sector allocation size must be 1..255");

            string DiskName = Fs.GetFilesystemOption("os9", "name", "NYAFS") ?? "";
            if (DiskName.Length > 32)
                throw new InvalidOperationException("OS-9 disk name is limited to 32 characters");

            BitmapBytes = (TotalSectors + 7) / 8;
            BitmapSectors = (BitmapBytes + SectorSize - 1) / SectorSize;
            if (BitmapBytes > 0xFFFF)
                throw new InvalidOperationException("OS-9 bitmap does not fit into DD.MAP");

            RootFdLsn = 1 + BitmapSectors;
            if (RootFdLsn + 1 >= TotalSectors)
                throw new InvalidOperationException("OS-9 disk is too small for the bitmap and root directory");

            var Root = new Node
            {
                Name = "",
                Directory = true,
                Mode = 0x1ED,
                Parent = null
            };
            Collect(Root, Fs.Fs.Root);

            Used = new bool[TotalSectors];
            for (int I = 0; I <= BitmapSectors; I++)
                Used[I] = true;
            Used[RootFdLsn] = true;

            Cursor = RootFdLsn + 1;
            Root.FdLsn = RootFdLsn;
            Root.FdSize = DirectorySize(Root);
            Root.Segments.AddRange(Allocate(DirectorySectors(Root)));
            AllocateChildren(Root);

            long TotalBytes = (long)TotalSectors * SectorSize;
            if (TotalBytes > int.MaxValue)
                throw new InvalidOperationException("OS-9 image is too large");
            FsData = new byte[(int)TotalBytes];
            WriteVolumeDescriptor(DiskName, Fs.GetFilesystemOption("os9", "fmt", null));
            WriteBitmap();
            WriteFileDescriptor(Root);
            WriteDirectory(Root);
            WriteChildren(Root);
        }

        private static void GetGeometry(LinuxFilesystem Fs, out int Tracks, out int SectorsPerTrack,
            out int SectorSize)
        {
            long Size = Fs.FsSize;
            foreach (int Sector in new[] { 256, 512 })
            {
                foreach (int TrackCount in new[] { 35, 40, 80 })
                {
                    if ((long)TrackCount * 18 * Sector == Size)
                    {
                        Tracks = TrackCount;
                        SectorsPerTrack = 18;
                        SectorSize = Sector;
                        return;
                    }
                }
            }

            Tracks = GetIntOption(Fs, "os9", "tracks", 35);
            SectorsPerTrack = GetIntOption(Fs, "os9", "spt", 18);
            SectorSize = GetIntOption(Fs, "os9", "sector-size", 256);

            if ((Tracks != 35) && (Tracks != 40) && (Tracks != 80))
                throw new InvalidOperationException("OS-9 tracks must be 35, 40 or 80");
            if ((SectorsPerTrack < 1) || (SectorsPerTrack > 255))
                throw new InvalidOperationException("OS-9 sectors per track must be 1..255");
            if ((SectorSize != 256) && (SectorSize != 512))
                throw new InvalidOperationException("OS-9 sector size must be 256 or 512");
        }

        private static int GetIntOption(LinuxFilesystem Fs, string Format, string Name, int Default)
        {
            string Text = Fs.GetFilesystemOption(Format, Name, null);
            if (String.IsNullOrEmpty(Text))
                return Default;
            if (!int.TryParse(Text, out int Value))
                throw new InvalidOperationException("Invalid OS-9 option " + Name + ": " + Text);
            return Value;
        }

        private static void Collect(Node Target, Dir Directory)
        {
            foreach (var Item in Directory.Items)
            {
                if (Item is Dir DirItem)
                {
                    var Child = new Node
                    {
                        Name = DirItem.ShortFilename,
                        Directory = true,
                        Mode = DirItem.Mode,
                        Parent = Target
                    };
                    Target.Children.Add(Child);
                    Collect(Child, DirItem);
                }
                else
                {
                    byte[] Content;
                    if (Item is File FileItem)
                        Content = FileItem.Content ?? Array.Empty<byte>();
                    else if (Item is SymLink Link)
                        Content = Encoding.ASCII.GetBytes(Link.Target ?? "");
                    else
                        throw new InvalidOperationException("Unsupported OS-9 item: " + Item.ItemType);

                    Target.Children.Add(new Node
                    {
                        Name = Item.ShortFilename,
                        Directory = false,
                        Mode = Item.Mode,
                        Content = Content,
                        Parent = Target
                    });
                }
            }
        }

        private static uint DirectorySize(Node Node) =>
            (uint)(DirEntrySize * (2 + Node.Children.Count));

        private int DirectorySectors(Node Node)
        {
            int Needed = ((int)Node.FdSize + SectorSize - 1) / SectorSize;
            int Sectors = Math.Max(Needed, SectorAllocationSize);
            if (SectorAllocationSize > 1)
                Sectors = ((Sectors + SectorAllocationSize - 1) / SectorAllocationSize) *
                    SectorAllocationSize;
            return Sectors;
        }

        private void AllocateChildren(Node Parent)
        {
            foreach (var Child in Parent.Children)
            {
                Child.FdLsn = Allocate(1)[0].Lsn;

                if (Child.Directory)
                {
                    Child.FdSize = DirectorySize(Child);
                    Child.Segments.AddRange(Allocate(DirectorySectors(Child)));
                    AllocateChildren(Child);
                }
                else
                {
                    Child.FdSize = (uint)(Child.Content?.Length ?? 0);
                    int Sectors = (int)((Child.FdSize + SectorSize - 1) / SectorSize);
                    if (Sectors > 0)
                        Child.Segments.AddRange(Allocate(Sectors));
                }
            }
        }

        private List<Segment> Allocate(int Count)
        {
            var Result = new List<Segment>();
            while (Count > 0)
            {
                while ((Cursor < TotalSectors) && Used[Cursor])
                    Cursor++;
                if (Cursor >= TotalSectors)
                    throw new InvalidOperationException("OS-9 image is full");

                int Start = Cursor;
                int Run = 0;
                while ((Count > 0) && (Cursor < TotalSectors) && !Used[Cursor])
                {
                    Used[Cursor] = true;
                    Cursor++;
                    Count--;
                    Run++;
                }
                Result.Add(new Segment { Lsn = Start, Sectors = Run });
            }

            if (Result.Count > SegmentCount)
                throw new InvalidOperationException(
                    "OS-9 file needs more than 48 segments (image is too fragmented)");
            return Result;
        }

        private void WriteVolumeDescriptor(string DiskName, string FormatOverride)
        {
            int Offset = 0;
            WriteBe24(Offset, TotalSectors);
            FsData[Offset + 3] = (byte)SectorsPerTrack;
            WriteBe16(Offset + 4, BitmapBytes);
            WriteBe16(Offset + 6, 1); // sectors per cluster
            WriteBe24(Offset + 8, RootFdLsn);
            WriteBe16(Offset + 0x0B, 0); // owner
            FsData[Offset + 0x0D] = 0xFF;
            WriteBe16(Offset + 0x0E, 0x0180);
            byte Format = 0x02;
            if (!String.IsNullOrEmpty(FormatOverride) &&
                !byte.TryParse(FormatOverride, out Format))
                throw new InvalidOperationException("Invalid OS-9 DD.FMT value: " + FormatOverride);
            FsData[Offset + 0x10] = Format;
            WriteBe16(Offset + 0x11, SectorsPerTrack);
            WriteBe16(Offset + 0x13, 0);
            WriteBe24(Offset + 0x15, 0);
            WriteBe16(Offset + 0x18, 0);

            DateTime Now = DateTime.UtcNow;
            WriteDate(Offset + 0x1A, Now, 5);
            WriteName(Offset + 0x1F, 32, DiskName);

            // Default 6809 path descriptor copied by `os9 format`.
            FsData[Offset + 0x3F] = 0x01; // DT_os9
            FsData[Offset + 0x40] = 0x01; // drive
            FsData[Offset + 0x41] = 0x00;
            FsData[Offset + 0x42] = 0x20;
            FsData[Offset + 0x43] = 0x01; // density
            WriteBe16(Offset + 0x44, Tracks);
            FsData[Offset + 0x46] = 0x01; // sides
            FsData[Offset + 0x47] = 0x00;
            WriteBe16(Offset + 0x48, SectorsPerTrack);
            WriteBe16(Offset + 0x4A, SectorsPerTrack);
            FsData[Offset + 0x4C] = 0x03; // interleave
            FsData[Offset + 0x4D] = (byte)SectorAllocationSize;
            FsData[Offset + 0x68] = (byte)(SectorSize / 256);
        }

        private void WriteBitmap()
        {
            int Bytes = BitmapSectors * SectorSize;
            var Bitmap = new byte[Bytes];
            int Bits = Bytes * 8;
            for (int I = 0; I < Bits; I++)
            {
                bool Allocated = (I >= TotalSectors) || Used[I];
                if (Allocated)
                    Bitmap[I / 8] |= (byte)(1 << (7 - (I % 8)));
            }
            Array.Copy(Bitmap, 0, FsData, SectorSize, Bytes);
        }

        private void WriteFileDescriptor(Node Node)
        {
            var Fd = new byte[FdSize];
            Fd[0] = Node.Directory ? (byte)0xBF : (byte)(((Node.Mode & 0x92) == 0) ? 0x2D : 0x3F);
            Fd[1] = 0;
            Fd[2] = 0;

            DateTime Now = DateTime.UtcNow;
            WriteDate(Fd, 3, Now, 5);
            Fd[8] = 1; // links
            WriteBe32(Fd, 9, Node.FdSize);
            WriteDate(Fd, 13, Now, 3);

            for (int I = 0; I < Node.Segments.Count; I++)
            {
                int Offset = SegmentOffset + I * SegmentSize;
                WriteBe24(Fd, Offset, Node.Segments[I].Lsn);
                WriteBe16(Fd, Offset + 3, Node.Segments[I].Sectors);
            }

            Array.Copy(Fd, 0, FsData, (long)Node.FdLsn * SectorSize, FdSize);
        }

        private void WriteDirectory(Node Node)
        {
            int Size = (int)Node.FdSize;
            var Content = new byte[Size];
            int Position = 0;

            int ParentLsn = Node.Parent?.FdLsn ?? Node.FdLsn;
            WriteDirectoryEntry(Content, Position, "..", ParentLsn);
            Position += DirEntrySize;
            WriteDirectoryEntry(Content, Position, ".", Node.FdLsn);
            Position += DirEntrySize;

            foreach (var Child in Node.Children)
            {
                WriteDirectoryEntry(Content, Position, Child.Name, Child.FdLsn);
                Position += DirEntrySize;
            }

            WriteAcrossSegments(Node.Segments, Content, 0, Size);
        }

        private void WriteChildren(Node Node)
        {
            foreach (var Child in Node.Children)
            {
                WriteFileDescriptor(Child);
                if (Child.Directory)
                    WriteDirectory(Child);
                else
                    WriteAcrossSegments(Child.Segments, Child.Content, 0,
                        Child.Content?.Length ?? 0);
                WriteChildren(Child);
            }
        }

        private void WriteAcrossSegments(List<Segment> Segments, byte[] Content, int Start, int Size)
        {
            int Position = Start;
            int Remaining = Size;
            foreach (var Segment in Segments)
            {
                for (int I = 0; I < Segment.Sectors; I++)
                {
                    if (Remaining <= 0)
                        return;
                    long Offset = (long)(Segment.Lsn + I) * SectorSize;
                    int Length = Math.Min(SectorSize, Remaining);
                    Array.Copy(Content, Position, FsData, Offset, Length);
                    Position += Length;
                    Remaining -= Length;
                }
            }

            if (Remaining > 0)
                throw new InvalidOperationException("OS-9 segment list is shorter than the file");
        }

        private static void WriteDirectoryEntry(byte[] Content, int Offset, string Name, int Lsn)
        {
            WriteName(Content, Offset, NameLength, Name);
            WriteBe24(Content, Offset + NameLength, Lsn);
        }

        private static void WriteName(byte[] Buffer, int Offset, int Length, string Name)
        {
            for (int I = 0; I < Length; I++)
                Buffer[Offset + I] = 0;

            for (int I = 0; I < Name.Length; I++)
                Buffer[Offset + I] = (byte)Name[I];
            if (Name.Length > 0)
                Buffer[Offset + Name.Length - 1] |= (byte)0x80;
        }

        private void WriteName(int Offset, int Length, string Name) =>
            WriteName(FsData, Offset, Length, Name);

        private static void WriteDate(byte[] Buffer, int Offset, DateTime Time, int Length)
        {
            Buffer[Offset + 0] = (byte)(Time.Year - 1900);
            Buffer[Offset + 1] = (byte)Time.Month;
            Buffer[Offset + 2] = (byte)Time.Day;
            if (Length >= 5)
            {
                Buffer[Offset + 3] = (byte)Time.Hour;
                Buffer[Offset + 4] = (byte)Time.Minute;
            }
        }

        private void WriteDate(int Offset, DateTime Time, int Length) =>
            WriteDate(FsData, Offset, Time, Length);

        private void WriteBe24(int Offset, int Value)
        {
            FsData[Offset + 0] = (byte)((Value >> 16) & 0xFF);
            FsData[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            FsData[Offset + 2] = (byte)(Value & 0xFF);
        }

        private void WriteBe16(int Offset, int Value)
        {
            FsData[Offset + 0] = (byte)((Value >> 8) & 0xFF);
            FsData[Offset + 1] = (byte)(Value & 0xFF);
        }

        private static void WriteBe24(byte[] Buffer, int Offset, int Value)
        {
            Buffer[Offset + 0] = (byte)((Value >> 16) & 0xFF);
            Buffer[Offset + 1] = (byte)((Value >> 8) & 0xFF);
            Buffer[Offset + 2] = (byte)(Value & 0xFF);
        }

        private static void WriteBe16(byte[] Buffer, int Offset, int Value)
        {
            Buffer[Offset + 0] = (byte)((Value >> 8) & 0xFF);
            Buffer[Offset + 1] = (byte)(Value & 0xFF);
        }

        private static void WriteBe32(byte[] Buffer, int Offset, uint Value)
        {
            Buffer[Offset + 0] = (byte)((Value >> 24) & 0xFF);
            Buffer[Offset + 1] = (byte)((Value >> 16) & 0xFF);
            Buffer[Offset + 2] = (byte)((Value >> 8) & 0xFF);
            Buffer[Offset + 3] = (byte)(Value & 0xFF);
        }
    }
}
