using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>Detected OS-9 RBF disk layout.</summary>
    public enum Os9RbfFormat
    {
        Os9_6809,
        Os9_68k,
        Os9000BigEndian,
        Os9000LittleEndian
    }

    /// <summary>
    /// Read-only OS-9 RBF (Random Block File manager) reader.
    ///
    /// Supports OS-9/6809 (CoCo OS-9 Level 1/2, NitrOS-9, 256-byte sectors,
    /// including the CoCo hard-disk half-sector layout), OS-9/68k RBF
    /// (256-4096-byte sectors, 28-byte names + 32-bit FD LSNs, DD_LSNSIZE,
    /// bitmap and sync fields) and OS-9000 RBF in both big- and little-endian
    /// byte orders (ID block, FD rings, inline small files, 43-character
    /// names). Raw images, PC OS-9000 disks with a 512-byte boot sector,
    /// MBR-partitioned disks and Amiga RDB (.hdf) containers are detected.
    /// </summary>
    public sealed class Os9RbfReader : IFilesystemReader
    {
        private const int DirEntrySize = 32;
        private const int FdHeaderSize = 256;
        private const int FdSegmentOffset = 16;
        private const int FdSegmentSize = 5;

        private const uint Os9kIdSync = 0xADB0B0AD;
        private const uint Os9kFdSync = 0xFDB0B0FD;
        private const int Os9kDirEntrySize = 64;
        private const int Os9kFdHeader = 48;
        private const int Os9kFdLinkSize = 8;
        private const int Os9kNameMax = 43;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class VolumeGeometry
        {
            public Os9RbfFormat Format;
            public long BaseOffset;
            public int BlockSize;
            public int Stride;
            public int TotalBlocks;
            public int RootLsn;
            public int MapBytes;
            public int Cluster;
            public bool Is9000;
            public bool LittleEndian;
            public bool HalfSectors;
            public bool BootSector;
            public int? MbrIndex;
            public string VolumeName = "";
        }

        private sealed class FileDescriptor
        {
            public byte Attributes;
            public uint Flags;
            public uint User;
            public uint Group;
            public byte Links;
            public uint Size;
            public DateTime Modified = DateTime.MinValue;
            public DateTime Created = DateTime.MinValue;
            public bool Directory;
            public bool SymLink;
            public bool Small;
            public byte[] SmallData;
            public readonly List<(int Lsn, int Sectors)> Segments = new List<(int, int)>();
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public NodeKind Kind;
            public uint Mode;
            public uint User;
            public uint Group;
            public uint InodeId;
            public uint LinkCount = 1;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public byte[] Content;
            public string Target;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly VolumeGeometry Geometry;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        public long VolumeBytes => Data.Length;
        public string VolumeName => Geometry.VolumeName;
        public Os9RbfFormat Format => Geometry.Format;
        public int SectorSize => Geometry.BlockSize;
        public int BlockSize => Geometry.BlockSize;
        public int TotalBlocks => Geometry.TotalBlocks;
        public bool HalfSectors => Geometry.HalfSectors;
        public bool HasBootSector => Geometry.BootSector;
        public int? MbrIndex => Geometry.MbrIndex;
        public long BaseOffset => Geometry.BaseOffset;

        public Os9RbfReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryGetGeometry(this.Data, out VolumeGeometry Geometry) || (Geometry == null))
                throw new InvalidOperationException("Not an OS-9 RBF filesystem");
            this.Geometry = Geometry;

            Root = new Node
            {
                Name = "",
                Path = "",
                Kind = NodeKind.Directory,
                Mode = 0x1ED,
                InodeId = Geometry.Is9000 ? (uint)Geometry.RootLsn : 0
            };
            Nodes[""] = Root;

            if (Geometry.Is9000)
            {
                FileDescriptor RootFd = ReadOs9000Node(Geometry.RootLsn);
                if ((RootFd == null) || !RootFd.Directory)
                    throw new InvalidOperationException("OS-9000 root file descriptor is invalid");
                Root.Mode = ModeForOs9000(RootFd, true);
                Root.User = RootFd.User;
                Root.Group = RootFd.Group;
                Root.Created = RootFd.Created;
                Root.Modified = RootFd.Modified;
                Root.LinkCount = Math.Max(1u, RootFd.Links);
                BuildOs9000Directory(Root, RootFd, new HashSet<int>(), 0);
            }
            else
            {
                FileDescriptor RootFd = ReadFileDescriptor(Geometry.RootLsn);
                if ((RootFd == null) || !RootFd.Directory)
                    throw new InvalidOperationException("OS-9 root file descriptor is invalid");
                Root.Mode = ModeFor(RootFd, true);
                Root.User = RootFd.User;
                Root.Group = RootFd.Group;
                Root.Created = RootFd.Created;
                Root.Modified = RootFd.Modified;
                Root.LinkCount = Math.Max(1u, RootFd.Links);
                BuildDirectory(Root, RootFd, new HashSet<int>(), 0);
            }
        }

        public static bool IsOs9Rbf(byte[] Data, string SourceName) =>
            TryGetGeometry(Data, out _);

        private static bool IsPowerOfTwoSize(int Value) =>
            (Value >= 256) && (Value <= 4096) && ((Value & (Value - 1)) == 0);

        private static int ReadBe16(byte[] Buffer, long Offset)
        {
            int Off = checked((int)Offset);
            if ((Off < 0) || (Off + 2 > Buffer.Length))
                return 0;
            return (Buffer[Off] << 8) | Buffer[Off + 1];
        }

        private static int ReadBe24(byte[] Buffer, long Offset)
        {
            int Off = checked((int)Offset);
            if ((Off < 0) || (Off + 3 > Buffer.Length))
                return 0;
            return (Buffer[Off] << 16) | (Buffer[Off + 1] << 8) | Buffer[Off + 2];
        }

        private static uint ReadBe32(byte[] Buffer, long Offset)
        {
            int Off = checked((int)Offset);
            if ((Off < 0) || (Off + 4 > Buffer.Length))
                return 0;
            return ((uint)Buffer[Off] << 24) | ((uint)Buffer[Off + 1] << 16) |
                ((uint)Buffer[Off + 2] << 8) | Buffer[Off + 3];
        }

        private static ushort ReadU16(byte[] Buffer, int Offset, bool Little)
        {
            if ((Offset < 0) || (Offset + 2 > Buffer.Length))
                return 0;
            return Little
                ? (ushort)(Buffer[Offset] | (Buffer[Offset + 1] << 8))
                : (ushort)((Buffer[Offset] << 8) | Buffer[Offset + 1]);
        }

        private static uint ReadU32(byte[] Buffer, int Offset, bool Little)
        {
            if ((Offset < 0) || (Offset + 4 > Buffer.Length))
                return 0;
            if (Little)
                return Buffer[Offset] | ((uint)Buffer[Offset + 1] << 8) |
                    ((uint)Buffer[Offset + 2] << 16) | ((uint)Buffer[Offset + 3] << 24);
            return ((uint)Buffer[Offset] << 24) | ((uint)Buffer[Offset + 1] << 16) |
                ((uint)Buffer[Offset + 2] << 8) | Buffer[Offset + 3];
        }

        private static bool TryGetGeometry(byte[] Data, out VolumeGeometry Geometry)
        {
            Geometry = null;
            if ((Data == null) || (Data.Length < 512))
                return false;

            // Direct Amiga RDB/HDF container: find an OS-9 partition.
            if (AmigaRdb.IsRdb(Data) && AmigaRdb.TryParse(Data, out var Parts))
            {
                foreach (var Part in Parts)
                {
                    if ((Part.Offset < 0) || (Part.Offset >= Data.Length))
                        continue;
                    int Start = checked((int)Part.Offset);
                    int End = (int)Math.Min(Data.Length, Part.Offset + Part.Length);
                    if (ProbeAt(Data, Start, End, null, out Geometry))
                        return true;
                }
                return false;
            }

            // AmiFUSE leaves any image with an RDSK block in its first
            // 16 sectors to the RDB code.
            int HeadLength = Math.Min(Data.Length, 16 * 512);
            for (int I = 0; I + 4 <= HeadLength; I += 512)
            {
                if ((Data[I] == 'R') && (Data[I + 1] == 'D') &&
                    (Data[I + 2] == 'S') && (Data[I + 3] == 'K'))
                    return false;
            }

            if (ProbeAt(Data, 0, Data.Length, null, out Geometry))
                return true;

            if (!TryParseMbr(Data, out var Partitions))
                return false;
            foreach (var Part in Partitions)
            {
                long Start = (long)Part.Lba * 512L;
                if ((Start < 0) || (Start >= Data.Length))
                    continue;
                long EndLong = Start + (long)Part.Sectors * 512L;
                if (EndLong < Start)
                    EndLong = Data.Length;
                int End = (int)Math.Min(Data.Length, EndLong);
                if ((End - Start) < 512)
                    continue;
                if (ProbeAt(Data, (int)Start, End, Part.Index, out Geometry))
                    return true;
            }
            return false;
        }

        private readonly struct MbrPartition
        {
            public readonly int Index;
            public readonly uint Lba;
            public readonly uint Sectors;
            public MbrPartition(int Index, uint Lba, uint Sectors)
            {
                this.Index = Index;
                this.Lba = Lba;
                this.Sectors = Sectors;
            }
        }

        private static bool TryParseMbr(byte[] Data, out List<MbrPartition> Partitions)
        {
            Partitions = new List<MbrPartition>();
            if ((Data.Length < 512) || (Data[510] != 0x55) || (Data[511] != 0xAA))
                return false;
            bool HasAmiga = false;
            for (int I = 0; I < 4; I++)
            {
                int Off = 0x1BE + I * 16;
                byte Type = Data[Off + 4];
                if (Type == 0x76)
                    HasAmiga = true;
                uint Lba = (uint)(Data[Off + 8] | (Data[Off + 9] << 8) |
                    (Data[Off + 10] << 16) | (Data[Off + 11] << 24));
                uint Sectors = (uint)(Data[Off + 12] | (Data[Off + 13] << 8) |
                    (Data[Off + 14] << 16) | (Data[Off + 15] << 24));
                if ((Type != 0) && (Lba != 0) && (Sectors != 0))
                    Partitions.Add(new MbrPartition(I, Lba, Sectors));
            }
            if (HasAmiga)
            {
                Partitions.Clear();
                return false;
            }
            return Partitions.Count > 0;
        }

        private static bool ProbeAt(byte[] Data, int Base, int End, int? MbrIndex,
            out VolumeGeometry Geometry)
        {
            Geometry = null;
            for (int Boot = 0; Boot < 2; Boot++)
            {
                int Start = Base + (Boot != 0 ? 512 : 0);
                long Available = (long)End - Start;
                if (Available < 256)
                    continue;
                if (ProbeOs9000(Data, Start, Available, Boot != 0, MbrIndex, out Geometry))
                    return true;
                if (Boot == 0)
                {
                    if (ProbeLsn0(Data, Start, Available, MbrIndex, out Geometry))
                        return true;
                }
            }
            return false;
        }

        private static string DecodeOs9Name(byte[] Buffer, long Offset, int MaxLen)
        {
            var Chars = new List<char>(MaxLen);
            for (int I = 0; I < MaxLen; I++)
            {
                int Off = checked((int)(Offset + I));
                if (Off >= Buffer.Length)
                    break;
                byte B = Buffer[Off];
                if (B == 0)
                    break;
                Chars.Add((char)(B & 0x7F));
                if ((B & 0x80) != 0)
                    break;
            }
            return new string(Chars.ToArray()).TrimEnd(' ');
        }

        private static string DecodeOs9kName(byte[] Buffer, int Offset, int MaxLen)
        {
            var Chars = new List<char>(MaxLen);
            for (int I = 0; I < MaxLen; I++)
            {
                int Off = Offset + I;
                if (Off >= Buffer.Length)
                    break;
                byte B = Buffer[Off];
                if (B == 0)
                    break;
                Chars.Add((char)B);
            }
            return new string(Chars.ToArray()).TrimEnd(' ');
        }

        private static bool ProbeOs9000(byte[] Data, int Start, long Available,
            bool BootSector, int? MbrIndex, out VolumeGeometry Geometry)
        {
            Geometry = null;
            if ((Start < 0) || (Start + 96 > Data.Length))
                return false;
            if ((Data[Start] != 0xAD) || (Data[Start + 1] != 0xB0) ||
                (Data[Start + 2] != 0xB0) || (Data[Start + 3] != 0xAD))
                return false;

            bool Little;
            if (Data[Start + 88] == (byte)'L')
                Little = true;
            else if (Data[Start + 88] == (byte)'B')
                Little = false;
            else
            {
                int BeBlockSize = ReadBe16(Data, Start + 20);
                Little = !IsPowerOfTwoSize(BeBlockSize);
            }

            int BlockSize = ReadU16(Data, Start + 20, Little);
            uint Total = ReadU32(Data, Start + 8, Little);
            uint Root = ReadU32(Data, Start + 40, Little);
            uint Bitmap = ReadU32(Data, Start + 28, Little);
            if (!IsPowerOfTwoSize(BlockSize))
                return false;
            if (Total < 8)
                return false;
            if ((long)Total * BlockSize > Available)
                return false;
            if ((Root == 0) || (Root >= Total) || (Bitmap == 0) || (Bitmap >= Total))
                return false;
            if ((Start % BlockSize) != 0)
                return false;

            Geometry = new VolumeGeometry
            {
                Format = Little ? Os9RbfFormat.Os9000LittleEndian : Os9RbfFormat.Os9000BigEndian,
                BaseOffset = Start,
                BlockSize = BlockSize,
                Stride = BlockSize,
                TotalBlocks = checked((int)Total),
                RootLsn = checked((int)Root),
                MapBytes = 0,
                Cluster = 1,
                Is9000 = true,
                LittleEndian = Little,
                HalfSectors = false,
                BootSector = BootSector,
                MbrIndex = MbrIndex,
                VolumeName = DecodeOs9kName(Data, Start + 56, 31)
            };
            return true;
        }

        private static bool Has68kFields(byte[] Data, long Offset)
        {
            return (ReadBe32(Data, Offset + 0x60) == 0x4372757A) ||
                (ReadBe32(Data, Offset + 0x64) != 0) ||
                (ReadBe16(Data, Offset + 0x68) != 0) ||
                (ReadBe16(Data, Offset + 0x6A) != 0);
        }

        private static bool LayoutOk(byte[] Data, int Base, long Available, int SectorSize,
            bool Half)
        {
            int Stride = Half ? 512 : SectorSize;
            int Total = ReadBe24(Data, Base + 0x00);
            int MapBytes = ReadBe16(Data, Base + 0x04);
            int Cluster = ReadBe16(Data, Base + 0x06);
            int Root = ReadBe24(Data, Base + 0x08);
            if (Cluster == 0)
                Cluster = 1;
            if ((Total < 4) || ((long)Total * Stride > Available))
                return false;
            if ((Cluster & (Cluster - 1)) != 0)
                return false;
            // Real OS-9 disks round DD.MAP down to whole bytes (for example
            // 630 sectors with 78 map bytes on a 35T/18S CoCo disk), so the
            // last partial byte of 8 sectors may be omitted.
            if ((long)MapBytes * 8L * Cluster + 8L < Total)
                return false;
            uint MapLsn = ReadBe32(Data, Base + 0x64);
            if ((MapLsn != 0) && (MapLsn != 1))
                return false;
            int MapSectors = (MapBytes + SectorSize - 1) / SectorSize;
            int FirstData = 1 + MapSectors;
            if ((Root < FirstData) || (Root >= Total))
                return false;
            long FdOffset = Base + (long)Root * Stride;
            if ((FdOffset < 0) || (FdOffset + FdHeaderSize > Data.Length))
                return false;
            if ((Data[(int)FdOffset] & 0x80) == 0)
                return false;
            uint Size = ReadBe32(Data, FdOffset + 0x09);
            int Seg = ReadBe24(Data, FdOffset + 0x10);
            int SegLen = ReadBe16(Data, FdOffset + 0x13);
            if ((Size < 2 * DirEntrySize) || (SegLen == 0))
                return false;
            if ((Seg < FirstData) || ((long)Seg + SegLen > Total))
                return false;
            long DirOffset = Base + (long)Seg * Stride;
            if ((DirOffset < 0) || (DirOffset + 2 * DirEntrySize > Data.Length))
                return false;
            if ((Data[(int)DirOffset] != (byte)'.') ||
                (Data[(int)DirOffset + 1] != (byte)('.' | 0x80)) ||
                (Data[(int)DirOffset + DirEntrySize] != (byte)('.' | 0x80)))
                return false;
            if (ReadBe24(Data, DirOffset + DirEntrySize + 29) != Root)
                return false;
            return true;
        }

        private static bool ProbeLsn0(byte[] Data, int Start, long Available,
            int? MbrIndex, out VolumeGeometry Geometry)
        {
            Geometry = null;
            if ((Start < 0) || (Start + 256 > Data.Length))
                return false;
            bool Ext = Has68kFields(Data, Start);
            int LsnSize = ReadBe16(Data, Start + 0x68);
            var Tries = new List<(int Size, bool Half)>();
            if (LsnSize != 0)
            {
                if (!IsPowerOfTwoSize(LsnSize))
                    return false;
                Tries.Add((LsnSize, false));
            }
            else if (Ext)
            {
                Tries.Add((256, false));
                Tries.Add((512, false));
                Tries.Add((1024, false));
                Tries.Add((2048, false));
                Tries.Add((4096, false));
            }
            else
            {
                Tries.Add((256, false));
                Tries.Add((256, true));
                Tries.Add((512, false));
                Tries.Add((1024, false));
                Tries.Add((2048, false));
                Tries.Add((4096, false));
            }

            foreach (var (SectorSize, Half) in Tries)
            {
                if (!LayoutOk(Data, Start, Available, SectorSize, Half))
                    continue;
                int Stride = Half ? 512 : SectorSize;
                if ((Start % Stride) != 0)
                    continue;
                int Total = ReadBe24(Data, Start + 0x00);
                int MapBytes = ReadBe16(Data, Start + 0x04);
                int Cluster = ReadBe16(Data, Start + 0x06);
                int Root = ReadBe24(Data, Start + 0x08);
                if (Cluster == 0)
                    Cluster = 1;
                Geometry = new VolumeGeometry
                {
                    Format = ((SectorSize == 256) && !Ext) ? Os9RbfFormat.Os9_6809 : Os9RbfFormat.Os9_68k,
                    BaseOffset = Start,
                    BlockSize = SectorSize,
                    Stride = Stride,
                    TotalBlocks = Total,
                    RootLsn = Root,
                    MapBytes = MapBytes,
                    Cluster = Cluster,
                    Is9000 = false,
                    LittleEndian = false,
                    HalfSectors = Half,
                    BootSector = false,
                    MbrIndex = MbrIndex,
                    VolumeName = DecodeOs9Name(Data, Start + 0x1F, 32)
                };
                return true;
            }
            return false;
        }

        private bool InRange(long Offset, int Count) =>
            (Offset >= 0) && (Count >= 0) && (Offset + Count <= Data.Length);

        private byte[] ReadSector(int Lsn)
        {
            if ((Lsn < 0) || (Lsn >= Geometry.TotalBlocks))
                return null;
            long Offset = Geometry.BaseOffset + (long)Lsn * Geometry.Stride;
            if (!InRange(Offset, Geometry.BlockSize))
                return null;
            byte[] Result = new byte[Geometry.BlockSize];
            Buffer.BlockCopy(Data, checked((int)Offset), Result, 0, Geometry.BlockSize);
            return Result;
        }

        private FileDescriptor ReadFileDescriptor(int Lsn)
        {
            if ((Lsn < 1) || (Lsn >= Geometry.TotalBlocks))
                return null;
            byte[] Block = ReadSector(Lsn);
            if (Block == null)
                return null;
            int MaxSegments = (Geometry.BlockSize - FdSegmentOffset) / FdSegmentSize;
            if (MaxSegments < 1)
                return null;

            var Fd = new FileDescriptor
            {
                Attributes = Block[0],
                Group = Block[1],
                User = Block[2],
                Modified = ReadDate(Block, 3, 5),
                Links = Block[8],
                Size = ReadBe32(Block, 9),
                Created = ReadDate(Block, 13, 3),
                Directory = (Block[0] & 0x80) != 0
            };
            if (Fd.Size > (uint)Geometry.TotalBlocks * (uint)Geometry.BlockSize)
                return null;

            for (int I = 0; I < MaxSegments; I++)
            {
                int Offset = FdSegmentOffset + I * FdSegmentSize;
                if (Offset + FdSegmentSize > Block.Length)
                    break;
                int SegLsn = ReadBe24(Block, Offset);
                int SegSectors = ReadBe16(Block, Offset + 3);
                if ((SegLsn == 0) || (SegSectors == 0))
                    break;
                if ((SegLsn < 1) || (SegLsn >= Geometry.TotalBlocks) || (SegSectors < 1))
                    return null;
                if ((long)SegLsn + SegSectors > Geometry.TotalBlocks)
                    return null;
                Fd.Segments.Add((SegLsn, SegSectors));
            }
            return Fd;
        }

        private byte[] ReadContent(FileDescriptor Fd)
        {
            if (Fd.Size == 0)
                return Array.Empty<byte>();
            if (Fd.Size > Int32.MaxValue)
                return null;

            var Result = new byte[Fd.Size];
            long Written = 0;
            foreach (var Segment in Fd.Segments)
            {
                for (int I = 0; I < Segment.Sectors; I++)
                {
                    byte[] Sector = ReadSector(Segment.Lsn + I);
                    if (Sector == null)
                        return Result;
                    int Take = (int)Math.Min(Sector.Length, Result.Length - Written);
                    if (Take <= 0)
                        return Result;
                    Buffer.BlockCopy(Sector, 0, Result, (int)Written, Take);
                    Written += Take;
                    if (Written >= Result.Length)
                        return Result;
                }
            }
            return Result;
        }

        private void BuildDirectory(Node Parent, FileDescriptor DirFd, HashSet<int> Visiting, int Depth)
        {
            if (Depth > 64)
                return;

            byte[] Content = ReadContent(DirFd);
            if (Content == null)
                return;
            for (int Offset = 0; Offset + DirEntrySize <= Content.Length; Offset += DirEntrySize)
            {
                string Name = DecodeOs9Name(Content, Offset, 29);
                int Lsn = ReadBe24(Content, Offset + 29);
                if ((Name.Length == 0) || (Lsn == 0))
                    continue;
                if ((Name == ".") || (Name == ".."))
                    continue;

                FileDescriptor Fd = ReadFileDescriptor(Lsn);
                if (Fd == null)
                    continue;

                bool IsDirectory = Fd.Directory;
                var Child = new Node
                {
                    Name = Sanitize(Name),
                    Kind = IsDirectory ? NodeKind.Directory : NodeKind.File,
                    Mode = ModeFor(Fd, IsDirectory),
                    User = Fd.User,
                    Group = Fd.Group,
                    InodeId = (uint)Lsn,
                    LinkCount = Math.Max(1u, Fd.Links),
                    Created = Fd.Created,
                    Modified = Fd.Modified,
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
                {
                    try
                    {
                        BuildDirectory(Child, Fd, Visiting, Depth + 1);
                    }
                    finally
                    {
                        Visiting.Remove(Lsn);
                    }
                }
            }
        }

        private FileDescriptor ReadOs9000Node(int Lsn)
        {
            if ((Lsn <= 0) || (Lsn >= Geometry.TotalBlocks))
                return null;
            byte[] First = ReadSector(Lsn);
            if ((First == null) || !IsOs9000FdBlock(First))
                return null;

            uint Flag = ReadU32(First, 8, Geometry.LittleEndian);
            uint Group = ReadU16(First, 14, Geometry.LittleEndian);
            uint User = ReadU16(First, 16, Geometry.LittleEndian);
            uint Links = ReadU16(First, 18, Geometry.LittleEndian);
            uint Size = ReadU32(First, 20, Geometry.LittleEndian);
            uint CTime = ReadU32(First, 24, Geometry.LittleEndian);
            uint MTime = ReadU32(First, 32, Geometry.LittleEndian);
            if (Size > (uint)Geometry.TotalBlocks * (uint)Geometry.BlockSize)
                return null;

            var Fd = new FileDescriptor
            {
                Flags = Flag,
                Directory = (Flag & 0x8000) != 0,
                SymLink = (Flag & 0x2000) != 0,
                Small = (Flag & 0x10000) != 0,
                Links = (byte)Math.Min(Links, 255),
                Size = Size,
                User = User,
                Group = Group,
                Created = ReadOs9000Time(CTime),
                Modified = ReadOs9000Time(MTime)
            };

            if (Fd.Small)
            {
                int SmallMax = Geometry.BlockSize - Os9kFdHeader;
                if (Size > (uint)SmallMax)
                    return null;
                Fd.SmallData = new byte[Size];
                if (Size > 0)
                    Buffer.BlockCopy(First, Os9kFdHeader, Fd.SmallData, 0, (int)Size);
                return Fd;
            }

            int Slots = (Geometry.BlockSize - Os9kFdHeader - Os9kFdLinkSize) / 8;
            if (Slots < 1)
                return null;
            var Seen = new HashSet<int>();
            byte[] Block = First;
            int Current = Lsn;
            int Guard = 0;
            while ((Block != null) && (Guard++ < Geometry.TotalBlocks))
            {
                if (!Seen.Add(Current))
                    return null;
                for (int I = 0; I < Slots; I++)
                {
                    int Off = Os9kFdHeader + I * 8;
                    uint Start = ReadU32(Block, Off, Geometry.LittleEndian);
                    uint Count = ReadU32(Block, Off + 4, Geometry.LittleEndian);
                    if (Count == 0)
                        break;
                    if ((Start == 0) || (Start >= (uint)Geometry.TotalBlocks) ||
                        (Count > (uint)Geometry.TotalBlocks) ||
                        (Start > (uint)Geometry.TotalBlocks - Count))
                        return null;
                    Fd.Segments.Add(((int)Start, (int)Count));
                }
                int Next = (int)ReadU32(Block, Geometry.BlockSize - 4, Geometry.LittleEndian);
                if ((Next == Lsn) || (Next == 0))
                    break;
                if ((Next < 1) || (Next >= Geometry.TotalBlocks) || Seen.Contains(Next))
                    return null;
                Current = Next;
                Block = ReadSector(Current);
                if ((Block == null) || !IsOs9000FdBlock(Block))
                    return null;
            }
            return Fd;
        }

        private static bool IsOs9000FdBlock(byte[] Block)
        {
            return (Block.Length >= 4) && (Block[0] == 0xFD) && (Block[1] == 0xB0) &&
                (Block[2] == 0xB0) && (Block[3] == 0xFD);
        }

        private byte[] ReadOs9000Content(FileDescriptor Fd)
        {
            if (Fd.Small)
                return Fd.SmallData ?? Array.Empty<byte>();
            if (Fd.Size == 0)
                return Array.Empty<byte>();
            if (Fd.Size > Int32.MaxValue)
                return null;
            var Result = new byte[Fd.Size];
            long Written = 0;
            foreach (var Segment in Fd.Segments)
            {
                for (int I = 0; I < Segment.Sectors; I++)
                {
                    byte[] Block = ReadSector(Segment.Lsn + I);
                    if (Block == null)
                        return Result;
                    int Take = (int)Math.Min(Block.Length, Result.Length - Written);
                    if (Take <= 0)
                        return Result;
                    Buffer.BlockCopy(Block, 0, Result, (int)Written, Take);
                    Written += Take;
                    if (Written >= Result.Length)
                        return Result;
                }
            }
            return Result;
        }

        private void BuildOs9000Directory(Node Parent, FileDescriptor DirFd, HashSet<int> Visiting, int Depth)
        {
            if (Depth > 64)
                return;
            byte[] Content = ReadOs9000Content(DirFd);
            if (Content == null)
                return;
            for (int Offset = 0; Offset + Os9kDirEntrySize <= Content.Length; Offset += Os9kDirEntrySize)
            {
                if (Content[Offset] == 0)
                    continue;
                string Name = DecodeOs9kName(Content, Offset, Os9kNameMax);
                if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                    continue;
                int Lsn = (int)ReadU32(Content, Offset + 60, Geometry.LittleEndian);
                if ((Lsn <= 0) || (Lsn >= Geometry.TotalBlocks))
                    continue;
                FileDescriptor Fd = ReadOs9000Node(Lsn);
                if (Fd == null)
                    continue;

                NodeKind Kind = Fd.Directory ? NodeKind.Directory
                    : Fd.SymLink ? NodeKind.SymLink
                    : NodeKind.File;
                bool IsDirectory = Kind == NodeKind.Directory;
                byte[] Data = IsDirectory ? null : ReadOs9000Content(Fd);
                var Child = new Node
                {
                    Name = Sanitize(Name),
                    Kind = Kind,
                    Mode = ModeForOs9000(Fd, IsDirectory),
                    User = Fd.User,
                    Group = Fd.Group,
                    InodeId = (uint)Lsn,
                    LinkCount = Math.Max(1u, Fd.Links),
                    Created = Fd.Created,
                    Modified = Fd.Modified,
                    Content = (Kind == NodeKind.File) ? (Data ?? Array.Empty<byte>()) : null,
                    Target = (Kind == NodeKind.SymLink) && (Data != null)
                        ? Encoding.Latin1.GetString(Data) : null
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
                {
                    try
                    {
                        BuildOs9000Directory(Child, Fd, Visiting, Depth + 1);
                    }
                    finally
                    {
                        Visiting.Remove(Lsn);
                    }
                }
            }
        }

        private DateTime ReadOs9000Time(uint Value)
        {
            if (Value == 0)
                return DateTime.MinValue;
            // The handler's epoch flag is IDF_EPOCH70 (bit 0 of ID_FLAGS).
            bool Epoch70 = Geometry.Is9000 && (ReadFlagEpoch70());
            long Unix = Epoch70 ? (long)Value - 252460800L : (long)Value + 63072000L;
            if (Unix < 0)
                Unix = 0;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(Unix).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private bool ReadFlagEpoch70()
        {
            if (!Geometry.Is9000 || (Geometry.BaseOffset + 26 > Data.Length))
                return true;
            ushort Flags = ReadU16(Data, checked((int)Geometry.BaseOffset) + 24, Geometry.LittleEndian);
            return (Flags & 1) != 0;
        }

        private static uint ModeFor(FileDescriptor Fd, bool Directory)
        {
            if (Directory)
                return 0x1ED; // 0755
            bool Writable = ((Fd.Attributes & 0x02) != 0) || ((Fd.Attributes & 0x10) != 0);
            return Writable ? 0x1A4u : 0x124u; // 0644 / 0444
        }

        private static uint ModeForOs9000(FileDescriptor Fd, bool Directory)
        {
            uint Flags = Fd.Flags;
            uint Mode = 0;
            if ((Flags & 0x0001) != 0) Mode |= 0x100;
            if ((Flags & 0x0002) != 0) Mode |= 0x080;
            if ((Flags & 0x0004) != 0) Mode |= 0x040;
            if ((Flags & 0x0010) != 0) Mode |= 0x020;
            if ((Flags & 0x0020) != 0) Mode |= 0x010;
            if ((Flags & 0x0040) != 0) Mode |= 0x008;
            if ((Flags & 0x0100) != 0) Mode |= 0x004;
            if ((Flags & 0x0200) != 0) Mode |= 0x002;
            if ((Flags & 0x0400) != 0) Mode |= 0x001;
            if (Directory)
                return Mode == 0 ? 0x1EDu : Mode;
            return Mode == 0 ? 0x1A4u : Mode;
        }

        private static DateTime ReadDate(byte[] Buffer, int Offset, int Length)
        {
            if (Offset + Length > Buffer.Length)
                return DateTime.MinValue;

            int Year = 1900 + Buffer[Offset];
            int Month = Buffer[Offset + 1];
            int Day = Buffer[Offset + 2];
            int Hour = Length > 3 ? Buffer[Offset + 3] : 0;
            int Minute = Length > 4 ? Buffer[Offset + 4] : 0;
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

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            return (Node == null || Node.Kind == NodeKind.Directory) ? null : Node.Content;
        }

        public string ReadLink(string Path)
        {
            var Node = Find(Path);
            return (Node == null || Node.Kind != NodeKind.SymLink) ? null : Node.Target;
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Kind != NodeKind.Directory))
                return Array.Empty<FilesystemEntry>();

            var Parent = Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                FilesystemItemType Type = Child.Kind == NodeKind.Directory
                    ? FilesystemItemType.Directory
                    : Child.Kind == NodeKind.SymLink ? FilesystemItemType.SymLink
                    : FilesystemItemType.File;
                uint Size = Type == FilesystemItemType.Directory ? 0u
                    : (uint)(Child.Content?.Length ?? 0);
                var Entry = new FilesystemEntry(Type, Combine(Parent, Child.Name),
                    Child.User, Child.Group, Child.Mode, Size)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = Child.InodeId,
                    LinkCount = Child.LinkCount
                };
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.User;
            Group = Root.Group;
            Mode = Root.Mode;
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
