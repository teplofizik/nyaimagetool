using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only SpartaDOS / BW-DOS filesystem reader for Atari 8-bit .atr images.
    /// The filesystem is built from sector maps, a free-sector bitmap and
    /// 23-byte directory entries. Version bytes $20 (SpartaDOS 2/3, BW-DOS)
    /// and $21 (SpartaDOS X) are supported; sector sizes 128, 256 and 512.
    /// </summary>
    public sealed class SpartaDosReader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        public const int HeaderSize = 16;
        public const int EntrySize = 23;

        private const byte FlagLocked = 0x01;
        private const byte FlagHidden = 0x02;
        private const byte FlagArchived = 0x04;
        private const byte FlagInUse = 0x08;
        private const byte FlagDeleted = 0x10;
        private const byte FlagDirectory = 0x20;

        private sealed class Node
        {
            public string Name;
            public string Path;
            public bool IsDirectory;
            public uint Map;
            public uint Size;
            public byte Flags;
            public DateTime Modified = DateTime.MinValue;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly int SectorSize;
        private readonly int SectorCount;
        private readonly bool PackedBoot;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);

        public string VolumeName { get; }
        public byte Version { get; }
        public int TotalSectors { get; }
        public int FreeSectors { get; }
        public int BitmapFirst { get; }
        public int BitmapCount { get; }
        public int RootMap { get; }

        public long VolumeBytes => Data.Length;
        public int FileSystemSectorSize => SectorSize;
        public int FileSystemSectorCount => SectorCount;
        public bool IsComplete { get; private set; } = true;

        public SpartaDosReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if ((Data.Length < HeaderSize + 128 * 16) || (Data[0] != 0x96) || (Data[1] != 0x02))
                throw new InvalidOperationException("Not an Atari ATR image");

            SectorSize = Data[4] | (Data[5] << 8);
            if ((SectorSize != 128) && (SectorSize != 256) && (SectorSize != 512))
                throw new InvalidOperationException("Unsupported ATR sector size");
            if (Data.Length < HeaderSize + 128 * 4)
                throw new InvalidOperationException("ATR image is too small");

            // Sector 1 is always stored at the start of the data area. For
            // 256-byte ATR images the standard layout packs the three 128-byte
            // boot sectors before the 256-byte sectors begin; some tools write
            // full 256-byte slots for all sectors instead. Pick the layout that
            // matches the file length once the sector count is known.
            byte[] Boot = new byte[128];
            Buffer.BlockCopy(Data, HeaderSize, Boot, 0, 128);

            Version = Boot[0x20];
            if ((Version != 0x11) && (Version != 0x20) && (Version != 0x21))
                throw new InvalidOperationException("Not a SpartaDOS boot sector");

            int SizeCode = Boot[0x1F];
            int BootSectorSize = (SizeCode == 0x80) ? 128 : (SizeCode == 0x00) ? 256 : (SizeCode == 0x01) ? 512 : 0;
            if (BootSectorSize != SectorSize)
                throw new InvalidOperationException("SpartaDOS boot sector size code does not match ATR");

            RootMap = ReadU16(Boot, 0x09);
            TotalSectors = ReadU16(Boot, 0x0B);
            FreeSectors = ReadU16(Boot, 0x0D);
            BitmapCount = Boot[0x0F];
            BitmapFirst = ReadU16(Boot, 0x10);

            long Available = Data.Length - HeaderSize;
            long FullBytes = (long)TotalSectors * SectorSize;
            long PackedBytes = (TotalSectors >= 3)
                ? 3L * 128 + (long)(TotalSectors - 3) * SectorSize
                : long.MaxValue;
            if (SectorSize == 128)
                PackedBoot = false;
            else
                PackedBoot = Math.Abs(Available - PackedBytes) < Math.Abs(Available - FullBytes);
            SectorCount = TotalSectors;

            if ((TotalSectors == 0) || (FreeSectors > TotalSectors))
                throw new InvalidOperationException("SpartaDOS sector counts do not fit the image");
            if ((RootMap < 1) || (RootMap > TotalSectors) || (BitmapCount == 0) ||
                (BitmapFirst < 1) || (BitmapFirst + BitmapCount - 1 > TotalSectors) ||
                ((long)BitmapCount * SectorSize * 8 <= TotalSectors))
                throw new InvalidOperationException("SpartaDOS bitmap or root directory map is outside the disk");

            VolumeName = DecodeText(Boot, 0x16, 8, trim: true);
            Root = new Node { Name = "", Path = "", IsDirectory = true, Map = (uint)RootMap };
            Nodes[""] = Root;
            ReadDirectory(Root, new HashSet<uint>());
        }

        public static bool IsSpartaDos(byte[] Data, string SourceName = null)
        {
            if ((Data == null) || (Data.Length < HeaderSize + 128 * 16))
                return false;
            if ((Data[0] != 0x96) || (Data[1] != 0x02))
                return false;
            int SectorSize = Data[4] | (Data[5] << 8);
            if ((SectorSize != 128) && (SectorSize != 256) && (SectorSize != 512))
                return false;
            if (!String.IsNullOrEmpty(SourceName) &&
                !SourceName.EndsWith(".atr", StringComparison.OrdinalIgnoreCase))
                return false;
            try
            {
                new SpartaDosReader(Data, SourceName);
                return true;
            }
            catch
            {
                return false;
            }
        }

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

        private byte[] ReadSector(int Sector)
        {
            if ((Sector < 1) || (Sector > TotalSectors))
                return null;
            int Offset = SectorOffset(Sector);
            int Length = (PackedBoot && (Sector <= 3)) ? 128 : SectorSize;
            if ((Offset < 0) || (Offset + Length > Data.Length))
            {
                IsComplete = false;
                return null;
            }
            var Result = new byte[SectorSize];
            Buffer.BlockCopy(Data, Offset, Result, 0, Math.Min(Length, SectorSize));
            return Result;
        }

        private static ushort ReadU16(byte[] Buf, int Offset) =>
            (ushort)(Buf[Offset] | (Buf[Offset + 1] << 8));

        private static uint ReadU24(byte[] Buf, int Offset) =>
            (uint)(Buf[Offset] | (Buf[Offset + 1] << 8) | (Buf[Offset + 2] << 16));

        public bool IsFreeSector(int Sector)
        {
            if ((Sector < 1) || (Sector > TotalSectors))
                return false;
            int BitsPerSector = SectorSize * 8;
            int MapSector = BitmapFirst + Sector / BitsPerSector;
            byte[] Map = ReadSector(MapSector);
            if (Map == null)
            {
                IsComplete = false;
                return false;
            }
            int ByteIndex = (Sector % BitsPerSector) / 8;
            byte Mask = (byte)(0x80 >> (Sector % 8));
            return (Map[ByteIndex] & Mask) != 0;
        }

        private static char DecodeAtascii(byte B)
        {
            if ((B >= 0x20) && (B <= 0x7E))
                return (char)B;
            if (B >= 0x80)
            {
                byte Normal = (byte)(B & 0x7F);
                if ((Normal >= 0x20) && (Normal <= 0x7E))
                    return (char)Normal;
            }
            return '?';
        }

        private static string DecodeText(byte[] Buf, int Offset, int Length, bool trim)
        {
            var Sb = new StringBuilder(Length);
            for (int I = 0; I < Length; I++)
            {
                byte B = Buf[Offset + I];
                if (B == 0)
                    break;
                Sb.Append(DecodeAtascii(B));
            }
            string Result = Sb.ToString();
            if (trim)
                Result = Result.TrimEnd(' ');
            return Result;
        }

        private static string DecodeName(byte[] Buf, int Offset)
        {
            string Base = DecodeText(Buf, Offset + 6, 8, true);
            string Ext = DecodeText(Buf, Offset + 14, 3, true);
            string Name = Ext.Length > 0 ? Base + "." + Ext : Base;
            if ((Name.Length == 0) || (Name.Trim('.').Length == 0))
            {
                var Sb = new StringBuilder(Name.Length);
                foreach (char C in Name)
                    Sb.Append('_');
                Name = Sb.Length > 0 ? Sb.ToString() : "_";
            }
            Name = Name.Replace('/', '_').Replace('\\', '_');
            return Name;
        }

        private static DateTime DecodeTime(byte[] Buf, int Offset)
        {
            int Day = Buf[Offset];
            int Month = Buf[Offset + 1];
            int Year2 = Buf[Offset + 2];
            int Hour = Buf[Offset + 3];
            int Minute = Buf[Offset + 4];
            int Second = Buf[Offset + 5];
            if ((Day < 1) || (Day > 31) || (Month < 1) || (Month > 12) ||
                (Year2 < 0) || (Year2 > 99) || (Hour > 23) || (Minute > 59) || (Second > 59))
                return DateTime.MinValue;
            int Year = (Year2 < 80 ? 2000 : 1900) + Year2;
            try
            {
                var Time = new DateTime(Year, Month, Day, Hour, Minute, Second, DateTimeKind.Local);
                if (Day > DateTime.DaysInMonth(Year, Month))
                    return DateTime.MinValue;
                return new DateTime(Year, Month, Day, Hour, Minute, Second, DateTimeKind.Unspecified);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private byte[] ReadMappedData(uint Map, uint Length)
        {
            if (Length == 0)
                return Array.Empty<byte>();
            if ((Map == 0) || (Map > TotalSectors))
            {
                IsComplete = false;
                return null;
            }
            int Wanted = (int)((Length + (uint)SectorSize - 1) / (uint)SectorSize);
            var Maps = new List<uint>();
            var DataSectors = new List<uint>();
            var SeenMaps = new HashSet<uint>();
            uint Current = Map;
            while ((Current != 0) && (DataSectors.Count < Wanted))
            {
                if ((Current > TotalSectors) || !SeenMaps.Add(Current))
                {
                    IsComplete = false;
                    return null;
                }
                Maps.Add(Current);
                byte[] MapSector = ReadSector((int)Current);
                if (MapSector == null)
                {
                    IsComplete = false;
                    return null;
                }
                for (int Offset = 4; Offset + 2 <= SectorSize; Offset += 2)
                {
                    if (DataSectors.Count >= Wanted)
                        break;
                    uint Sector = ReadU16(MapSector, Offset);
                    if (Sector > TotalSectors)
                    {
                        IsComplete = false;
                        return null;
                    }
                    DataSectors.Add(Sector);
                }
                Current = ReadU16(MapSector, 0);
            }
            if (DataSectors.Count < Wanted)
            {
                IsComplete = false;
                return null;
            }

            var Result = new byte[Length];
            var Zero = new byte[SectorSize];
            for (int I = 0; I < Wanted; I++)
            {
                int Pos = I * SectorSize;
                int Take = Math.Min(SectorSize, (int)Length - Pos);
                byte[] SectorData;
                if (DataSectors[I] == 0)
                {
                    // Sector 0 means an unallocated sparse part of the file.
                    SectorData = Zero;
                }
                else
                {
                    SectorData = ReadSector((int)DataSectors[I]);
                    if (SectorData == null)
                    {
                        IsComplete = false;
                        return null;
                    }
                }
                Buffer.BlockCopy(SectorData, 0, Result, Pos, Take);
            }
            return Result;
        }

        private void ReadDirectory(Node Dir, HashSet<uint> Visited)
        {
            if (!Visited.Add(Dir.Map))
            {
                IsComplete = false;
                return;
            }

            byte[] Header = ReadMappedData(Dir.Map, EntrySize);
            if (Header == null)
            {
                IsComplete = false;
                return;
            }
            uint DirLength = ReadU24(Header, 3);
            if (DirLength < EntrySize)
            {
                IsComplete = false;
                return;
            }

            byte[] Raw = ReadMappedData(Dir.Map, DirLength);
            if (Raw == null)
            {
                IsComplete = false;
                return;
            }

            if (Dir == Root)
                Dir.Modified = DecodeTime(Raw, 17);

            for (int Offset = EntrySize; Offset + EntrySize <= Raw.Length; Offset += EntrySize)
            {
                byte Flags = Raw[Offset];
                if (Flags == 0)
                    break;
                if (((Flags & FlagDeleted) != 0) || ((Flags & FlagInUse) == 0))
                    continue;

                string Name = DecodeName(Raw, Offset);
                if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                    continue;

                bool IsDir = (Flags & FlagDirectory) != 0;
                uint Map = ReadU16(Raw, Offset + 1);
                uint Size = ReadU24(Raw, Offset + 3);
                string ChildPath = Dir.Path.Length == 0 ? Name : Dir.Path + "/" + Name;

                var Child = new Node
                {
                    Name = Name,
                    Path = ChildPath,
                    IsDirectory = IsDir,
                    Map = Map,
                    Size = IsDir ? 0 : Size,
                    Flags = Flags,
                    Modified = DecodeTime(Raw, Offset + 17)
                };
                Dir.Children.Add(Child);
                if (Nodes.ContainsKey(ChildPath))
                    IsComplete = false;
                else
                    Nodes[ChildPath] = Child;

                if (IsDir)
                    ReadDirectory(Child, Visited);
            }
        }

        private static string NormalizePath(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private Node Find(string Path)
        {
            string Key = NormalizePath(Path);
            return Nodes.TryGetValue(Key, out Node N) ? N : null;
        }

        public byte[] Read(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || N.IsDirectory)
                return null;
            return ReadMappedData(N.Map, N.Size);
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        private List<FileRange> GetFileSparseRanges(uint Map, uint Length)
        {
            var Result = new List<FileRange>();
            if ((Length == 0) || (Map == 0) || (Map > TotalSectors))
                return Result;
            int Wanted = (int)((Length + (uint)SectorSize - 1) / (uint)SectorSize);
            var SeenMaps = new HashSet<uint>();
            uint Current = Map;
            int Index = 0;
            while ((Current != 0) && (Index < Wanted))
            {
                if ((Current > TotalSectors) || !SeenMaps.Add(Current))
                {
                    IsComplete = false;
                    break;
                }
                byte[] MapSector = ReadSector((int)Current);
                if (MapSector == null)
                {
                    IsComplete = false;
                    break;
                }
                for (int Offset = 4; (Offset + 2 <= SectorSize) && (Index < Wanted); Offset += 2)
                {
                    uint Sector = ReadU16(MapSector, Offset);
                    if (Sector > TotalSectors)
                    {
                        IsComplete = false;
                        break;
                    }
                    if (Sector == 0)
                    {
                        long Start = (long)Index * SectorSize;
                        long End = Math.Min(Start + SectorSize, Length);
                        FileRangeUtil.AddRange(Result, Start, End, FileRangeKind.Hole, Length);
                    }
                    Index++;
                }
                Current = ReadU16(MapSector, 0);
            }
            if (Index < Wanted)
                IsComplete = false;
            return Result;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Find(Path);
            if ((Dir == null) || !Dir.IsDirectory)
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (Node Child in Dir.Children)
            {
                bool Locked = (Child.Flags & FlagLocked) != 0;
                uint Mode = Child.IsDirectory ? (Locked ? 0x16Du : 0x1EDu) : (Locked ? 0x124u : 0x1A4u);
                string FullPath = Child.Path;
                var Entry = new FilesystemEntry(
                    Child.IsDirectory ? FilesystemItemType.Directory : FilesystemItemType.File,
                    FullPath, 0, 0, Mode, Child.IsDirectory ? 0u : Child.Size)
                {
                    Modified = Child.Modified,
                    Created = DateTime.MinValue
                };
                if (!Child.IsDirectory)
                {
                    var Ranges = GetFileSparseRanges(Child.Map, Child.Size);
                    if (Ranges.Count > 0)
                        Entry.FileRanges.AddRange(Ranges);
                }
                Result.Add(Entry);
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

        public string GetDirectoryIdentity(string Path)
        {
            Node N = Find(Path);
            return ((N != null) && N.IsDirectory) ? ("spartados:" + N.Map.ToString()) : null;
        }
    }
}
