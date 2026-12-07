using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only OS-9 RBF (Random Block File manager) reader for 6809 OS-9
    /// disks (CoCo OS-9 Level 1/2) and compatible 256/512-byte-sector images.
    ///
    /// LSN0 identifies the disk, LSN1 holds the allocation bitmap, the root
    /// directory is a file descriptor (DD.DIR), directory entries are 32 bytes
    /// (29-byte name + 3-byte FD LSN) and a file descriptor stores up to 48
    /// (LSN, sector count) segments.
    /// </summary>
    public sealed class Os9RbfReader : IFilesystemReader
    {
        private const int DirEntrySize = 32;
        private const int NameLength = 29;
        private const int FdSize = 256;
        private const int SegmentOffset = 16;
        private const int SegmentCount = 48;
        private const int SegmentSize = 5;

        private sealed class FileDescriptor
        {
            public byte Attributes;
            public byte Owner;
            public byte Group;
            public byte Links;
            public uint Size;
            public DateTime Modified;
            public readonly List<(int Lsn, int Sectors)> Segments = new List<(int, int)>();
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public bool Directory;
            public uint Mode;
            public uint User;
            public uint Group;
            public byte[] Content;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly int SectorSize;
        private readonly int TotalSectors;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        public long VolumeBytes => Data.Length;

        public Os9RbfReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryGetGeometry(this.Data, out SectorSize, out TotalSectors, out int RootLsn))
                throw new InvalidOperationException("Not an OS-9 RBF filesystem");

            Root = new Node { Name = "", Path = "", Directory = true, Mode = 0x1ED };
            Nodes[""] = Root;

            var RootFd = ReadFileDescriptor(RootLsn);
            if (RootFd == null)
                throw new InvalidOperationException("OS-9 root file descriptor is invalid");

            BuildDirectory(Root, RootFd, new HashSet<int>(), 0);
        }

        public static bool IsOs9Rbf(byte[] Data, string SourceName) =>
            TryGetGeometry(Data, out _, out _, out _);

        private static bool TryGetGeometry(byte[] Data, out int SectorSize, out int TotalSectors,
            out int RootLsn)
        {
            SectorSize = 0;
            TotalSectors = 0;
            RootLsn = 0;
            if ((Data == null) || (Data.Length < 3 * 256))
                return false;

            int Total = ReadBe24(Data, 0);
            int TrackSize = Data[3];
            int MapBytes = (Data[4] << 8) | Data[5];
            int Cluster = (Data[6] << 8) | Data[7];
            int DirLsn = ReadBe24(Data, 8);

            if ((Total < 4) || (Total > 0xFFFFFF))
                return false;
            if ((TrackSize < 1) || (TrackSize > 255))
                return false;
            if ((MapBytes < 1) || (MapBytes > Total))
                return false;
            if ((Cluster < 1) || (Cluster > 8))
                return false;
            if ((DirLsn < 1) || (DirLsn >= Total))
                return false;

            if ((Data.Length % Total) != 0)
                return false;
            int Size = Data.Length / Total;
            if ((Size != 256) && (Size != 512) && (Size != 1024) && (Size != 2048))
                return false;
            if (MapBytes * 8 * Cluster + 8 < Total)
                return false;

            int Spt = (Data[17] << 8) | Data[18];
            if ((Spt != 0) && (Spt != TrackSize) && (Spt != 0x12))
                return false;

            if ((DirLsn * (long)Size + FdSize) > Data.Length)
                return false;
            int Att = Data[DirLsn * Size];
            if ((Att & 0x80) == 0)
                return false;

            uint RootSize = ReadBe32(Data, DirLsn * Size + 9);
            if ((RootSize > (uint)(Total * Size)) || ((RootSize % DirEntrySize) != 0))
                return false;

            int SegmentLsn = ReadBe24(Data, DirLsn * Size + SegmentOffset);
            int SegmentSectors = (Data[DirLsn * Size + SegmentOffset + 3] << 8) |
                                 Data[DirLsn * Size + SegmentOffset + 4];
            if ((SegmentLsn < 1) || (SegmentLsn >= Total) || (SegmentSectors < 1))
                return false;
            if (SegmentLsn + SegmentSectors > Total)
                return false;

            SectorSize = Size;
            TotalSectors = Total;
            RootLsn = DirLsn;
            return true;
        }

        private FileDescriptor ReadFileDescriptor(int Lsn)
        {
            long Offset = (long)Lsn * SectorSize;
            if ((Lsn < 0) || (Lsn >= TotalSectors) || (Offset + FdSize > Data.Length))
                return null;

            var Fd = new FileDescriptor
            {
                Attributes = Data[Offset],
                Owner = Data[Offset + 1],
                Group = Data[Offset + 2],
                Links = Data[Offset + 8],
                Size = ReadBe32(Data, (int)Offset + 9),
                Modified = ReadDate(Data, (int)Offset + 3)
            };

            if (Fd.Size > (uint)TotalSectors * (uint)SectorSize)
                return null;

            for (int I = 0; I < SegmentCount; I++)
            {
                int OffsetSeg = (int)Offset + SegmentOffset + I * SegmentSize;
                int SegLsn = ReadBe24(Data, OffsetSeg);
                int SegSectors = (Data[OffsetSeg + 3] << 8) | Data[OffsetSeg + 4];
                if (SegLsn == 0)
                    break;
                if ((SegLsn < 1) || (SegLsn >= TotalSectors) || (SegSectors < 1))
                    return null;
                if (SegLsn + SegSectors > TotalSectors)
                    return null;
                Fd.Segments.Add((SegLsn, SegSectors));
            }

            return Fd;
        }

        private byte[] ReadContent(FileDescriptor Fd)
        {
            if (Fd.Size == 0)
                return Array.Empty<byte>();

            var Result = new byte[Fd.Size];
            int Written = 0;
            foreach (var Segment in Fd.Segments)
            {
                long Source = (long)Segment.Lsn * SectorSize;
                int Length = Segment.Sectors * SectorSize;
                Length = Math.Min(Length, Data.Length - (int)Source);
                Length = Math.Min(Length, Result.Length - Written);
                if (Length <= 0)
                    break;

                Array.Copy(Data, Source, Result, Written, Length);
                Written += Length;
                if (Written >= Result.Length)
                    break;
            }

            return Result;
        }

        private void BuildDirectory(Node Parent, FileDescriptor DirFd, HashSet<int> Visiting, int Depth)
        {
            if (Depth > 64)
                return;

            var Content = ReadContent(DirFd);
            for (int Offset = 0; Offset + DirEntrySize <= Content.Length; Offset += DirEntrySize)
            {
                string Name = DecodeName(Content, Offset);
                int Lsn = ReadBe24(Content, Offset + NameLength);
                if ((Name.Length == 0) || (Lsn == 0))
                    continue;
                if ((Name == ".") || (Name == ".."))
                    continue;

                var Fd = ReadFileDescriptor(Lsn);
                if (Fd == null)
                    continue;

                bool IsDirectory = (Fd.Attributes & 0x80) != 0;
                var Child = new Node
                {
                    Name = Sanitize(Name),
                    Directory = IsDirectory,
                    Mode = ModeFor(Fd, IsDirectory),
                    User = Fd.Owner,
                    Group = Fd.Group,
                    Content = IsDirectory ? null : ReadContent(Fd)
                };

                string Unique = Child.Name;
                string FullPath = Combine(Parent.Path, Unique);
                for (int Suffix = 2; Nodes.ContainsKey(FullPath); Suffix++)
                {
                    Unique = Child.Name + "~" + Suffix;
                    FullPath = Combine(Parent.Path, Unique);
                }
                Child.Name = Unique;
                Child.Path = FullPath;

                Parent.Children.Add(Child);
                Nodes[FullPath] = Child;

                if (IsDirectory && Visiting.Add(Lsn))
                    BuildDirectory(Child, Fd, Visiting, Depth + 1);
            }
        }

        private static uint ModeFor(FileDescriptor Fd, bool Directory)
        {
            if (Directory)
                return 0x1ED; // 0755

            bool Writable = ((Fd.Attributes & 0x02) != 0) || ((Fd.Attributes & 0x10) != 0);
            return Writable ? 0x1A4u : 0x124u; // 0644 / 0444
        }

        private static string DecodeName(byte[] Buffer, int Offset)
        {
            var Chars = new List<char>();
            for (int I = 0; I < NameLength; I++)
            {
                byte B = Buffer[Offset + I];
                if (B == 0)
                    break;
                if ((B & 0x80) != 0)
                {
                    Chars.Add((char)(B & 0x7F));
                    break;
                }
                Chars.Add((char)B);
            }
            return new string(Chars.ToArray()).TrimEnd(' ');
        }

        private static DateTime ReadDate(byte[] Buffer, int Offset)
        {
            if (Offset + 5 > Buffer.Length)
                return DateTime.MinValue;

            int Year = 1900 + Buffer[Offset];
            int Month = Buffer[Offset + 1];
            int Day = Buffer[Offset + 2];
            int Hour = Buffer[Offset + 3];
            int Minute = Buffer[Offset + 4];
            if ((Month < 1) || (Month > 12) || (Day < 1) || (Day > 31) ||
                (Hour > 23) || (Minute > 59))
                return DateTime.MinValue;

            try
            {
                return new DateTime(Year, Month, Day, Hour, Minute, 0, DateTimeKind.Utc);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private static int ReadBe24(byte[] Buffer, int Offset) =>
            (Buffer[Offset] << 16) | (Buffer[Offset + 1] << 8) | Buffer[Offset + 2];

        private static uint ReadBe32(byte[] Buffer, int Offset) =>
            ((uint)Buffer[Offset] << 24) | ((uint)Buffer[Offset + 1] << 16) |
            ((uint)Buffer[Offset + 2] << 8) | Buffer[Offset + 3];

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            return (Node == null || Node.Directory) ? null : Node.Content;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || !Node.Directory)
                return Array.Empty<FilesystemEntry>();

            var Parent = Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                Result.Add(new FilesystemEntry(
                    Child.Directory ? FilesystemItemType.Directory : FilesystemItemType.File,
                    Combine(Parent, Child.Name),
                    Child.User,
                    Child.Group,
                    Child.Mode,
                    Child.Directory ? 0u : (uint)Child.Content.Length));
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0x1ED;
            return true;
        }

        private static string Sanitize(string Name)
        {
            var Chars = Name.ToCharArray();
            for (int I = 0; I < Chars.Length; I++)
            {
                char C = Chars[I];
                if ((C < 0x20) || (C == 0x7F) || (C == '/') || (C == '\\'))
                    Chars[I] = '_';
            }
            return new string(Chars);
        }

        private Node Find(string Path)
        {
            var Key = Normalize(Path);
            return Nodes.TryGetValue(Key, out var Node) ? Node : null;
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;
    }
}
