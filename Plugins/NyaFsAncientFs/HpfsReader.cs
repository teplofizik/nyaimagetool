using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only OS/2 HPFS filesystem reader. Supports 512-byte sectors,
    /// FNODE/resident and external EAs (POSIX metadata, symlinks, devices),
    /// fragmented files through FNODE/ALSEC B+trees and multi-level
    /// directory B-trees.
    /// </summary>
    public sealed class HpfsReader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        private sealed class Extent
        {
            public uint FileSector;
            public uint Length;
            public uint DiskSector;
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public Node Parent;
            public FilesystemItemType Type;
            public bool IsDirectory;
            public uint User;
            public uint Group;
            public uint Perm;
            public uint Size;
            public uint FnodeLba;
            public uint RootDnodeLba;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public string SymlinkTarget;
            public uint DeviceMajor;
            public uint DeviceMinor;
            public readonly List<Extent> Extents = new List<Extent>();
            public readonly List<Node> Children = new List<Node>();
            public Dictionary<string, byte[]> Xattrs;
            public bool SpecialSeen;
            public DateTime SpecialCreated = DateTime.MinValue;
            public DateTime SpecialModified = DateTime.MinValue;
        }

        private readonly byte[] Data;
        private readonly uint TotalSectors;
        private readonly uint RootFnodeLba;
        private readonly uint DirBandStart;
        private readonly uint DirBandSectors;
        private readonly uint DirBandBitmapLba;
        private readonly Dictionary<uint, uint> HotfixMap = new Dictionary<uint, uint>();
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        public long VolumeBytes => Data.LongLength;
        public uint SectorsCount => TotalSectors;
        public uint RootFnode => RootFnodeLba;
        public uint DirBandStartSector => DirBandStart;
        public uint DirBandSectorCount => DirBandSectors;
        public bool IsComplete { get; private set; } = true;

        public HpfsReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsHpfs(this.Data))
                throw new InvalidOperationException("Not an HPFS filesystem image");

            int SuperOffset = 16 * HpfsFormat.SectorSize;
            TotalSectors = HpfsFormat.ReadU32(this.Data, SuperOffset + 0x10);
            if (TotalSectors == 0)
                TotalSectors = (uint)(this.Data.Length / HpfsFormat.SectorSize);
            RootFnodeLba = HpfsFormat.ReadU32(this.Data, SuperOffset + 0x0C);
            DirBandSectors = HpfsFormat.ReadU32(this.Data, SuperOffset + 0x30);
            DirBandStart = HpfsFormat.ReadU32(this.Data, SuperOffset + 0x34);
            DirBandBitmapLba = HpfsFormat.ReadU32(this.Data, SuperOffset + 0x3C);

            byte[] Spare = ReadSector(17);
            uint HotfixCount = Spare != null ? HpfsFormat.ReadU32(Spare, 0x14) : 0;
            uint HotfixUsed = Spare != null ? HpfsFormat.ReadU32(Spare, 0x10) : 0;
            if (Spare != null)
                LoadHotfixMap(Spare, HotfixCount, HotfixUsed);

            byte[] RootFnodeData = ReadSector(RootFnodeLba);
            if ((RootFnodeData == null) || (HpfsFormat.ReadU32(RootFnodeData, 0) != HpfsFormat.FnodeMagic))
                throw new InvalidOperationException("HPFS root FNODE is invalid");

            Root = new Node
            {
                Name = "",
                Path = "",
                Parent = null,
                Type = FilesystemItemType.Directory,
                IsDirectory = true,
                FnodeLba = RootFnodeLba
            };
            ApplyFnodeMetadata(Root, RootFnodeData, true, 0, 0, DateTime.MinValue, DateTime.MinValue);
            Root.RootDnodeLba = HpfsFormat.ReadU32(RootFnodeData, 0x48);
            if (Root.RootDnodeLba == 0)
                throw new InvalidOperationException("HPFS root directory has no DNODE");
            Nodes[""] = Root;

            WalkDirectory(Root, 0);
            if (Root.SpecialSeen)
            {
                Root.Created = Root.SpecialCreated;
                Root.Modified = Root.SpecialModified;
            }
        }

        public static bool IsHpfs(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 18 * HpfsFormat.SectorSize))
                return false;
            int Super = 16 * HpfsFormat.SectorSize;
            int Spare = 17 * HpfsFormat.SectorSize;
            if (HpfsFormat.ReadU32(Data, Super) != HpfsFormat.SuperMagic0 ||
                HpfsFormat.ReadU32(Data, Super + 4) != HpfsFormat.SuperMagic1)
                return false;
            if (HpfsFormat.ReadU32(Data, Spare) != HpfsFormat.SpareMagic0 ||
                HpfsFormat.ReadU32(Data, Spare + 4) != HpfsFormat.SpareMagic1)
                return false;
            byte Version = Data[Super + 8];
            byte FuncVersion = Data[Super + 9];
            if ((Version == 0) || (Version > 4) || (FuncVersion > 4))
                return false;
            uint Sectors = HpfsFormat.ReadU32(Data, Super + 0x10);
            uint Root = HpfsFormat.ReadU32(Data, Super + 0x0C);
            if ((Root < 0x12) || (Sectors <= Root))
                return false;
            return true;
        }

        private void LoadHotfixMap(byte[] Spare, uint Count, uint Used)
        {
            if ((Used == 0) || (Used > Count) || (Count > 256))
                return;
            uint MapLba = HpfsFormat.ReadU32(Spare, 0x0C);
            long Off = (long)MapLba * HpfsFormat.SectorSize;
            if ((MapLba == 0) || (Off < 0) || (Off + 2048 > Data.Length))
                return;
            byte[] Map = new byte[2048];
            Buffer.BlockCopy(Data, (int)Off, Map, 0, 2048);
            for (uint I = 0; I < Used; I++)
            {
                uint From = HpfsFormat.ReadU32(Map, (int)(I * 4));
                uint To = HpfsFormat.ReadU32(Map, (int)((Count + I) * 4));
                if ((From > 0) && (To > 0) && (From != To))
                    HotfixMap[From] = To;
            }
        }

        private bool ReadSector(uint Lba, byte[] Destination, int DestinationOffset)
        {
            if (HotfixMap.TryGetValue(Lba, out uint Remapped))
                Lba = Remapped;
            if (Lba >= TotalSectors)
            {
                IsComplete = false;
                return false;
            }
            long Offset = (long)Lba * HpfsFormat.SectorSize;
            if ((Offset < 0) || (Offset + HpfsFormat.SectorSize > Data.Length))
            {
                IsComplete = false;
                return false;
            }
            Buffer.BlockCopy(Data, (int)Offset, Destination, DestinationOffset, HpfsFormat.SectorSize);
            return true;
        }

        private byte[] ReadSector(uint Lba)
        {
            byte[] Result = new byte[HpfsFormat.SectorSize];
            if (!ReadSector(Lba, Result, 0))
                return null;
            return Result;
        }

        private byte[] ReadSectors(uint Lba, int Count)
        {
            byte[] Result = new byte[Count * HpfsFormat.SectorSize];
            for (int I = 0; I < Count; I++)
                ReadSector(Lba + (uint)I, Result, I * HpfsFormat.SectorSize);
            return Result;
        }

        private static DateTime ToDateTime(uint UnixSeconds)
        {
            if (UnixSeconds == 0)
                return DateTime.MinValue;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(UnixSeconds).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private static string NormalizePath(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return "";
            var Parts = new List<string>();
            foreach (string Part in Path.Split('/'))
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                    return null;
                Parts.Add(Part);
            }
            if (Parts.Count == 0)
                return "";
            return String.Join("/", Parts);
        }

        private Node Resolve(string Path)
        {
            string Norm = NormalizePath(Path);
            if (Norm == null)
                return null;
            Nodes.TryGetValue(Norm, out Node Result);
            return Result;
        }

        private void WalkDirectory(Node Dir, int Depth)
        {
            if (Depth > 64)
            {
                IsComplete = false;
                return;
            }
            var Visited = new HashSet<uint>();
            WalkDnode(Dir, Dir.RootDnodeLba, Visited, Depth, 0);
        }

        private void WalkDnode(Node Dir, uint Lba, HashSet<uint> Visited, int DirDepth, int TreeDepth)
        {
            if ((TreeDepth > 64) || !Visited.Add(Lba))
            {
                IsComplete = false;
                return;
            }
            byte[] Dn = ReadSectors(Lba, 4);
            if (HpfsFormat.ReadU32(Dn, 0) != HpfsFormat.DnodeMagic)
            {
                IsComplete = false;
                return;
            }
            uint FirstFree = HpfsFormat.ReadU32(Dn, 4);
            if ((FirstFree < HpfsFormat.DnodeHeaderSize) || (FirstFree > HpfsFormat.DnodeSize))
            {
                IsComplete = false;
                FirstFree = HpfsFormat.DnodeSize;
            }

            int Offset = HpfsFormat.DnodeHeaderSize;
            while (Offset + HpfsFormat.DirentHeaderSize <= FirstFree)
            {
                int Size = HpfsFormat.ReadU16(Dn, Offset);
                if ((Size < 32) || ((Size & 3) != 0) || (Offset + Size > HpfsFormat.DnodeSize))
                {
                    IsComplete = false;
                    break;
                }
                byte Flags = Dn[Offset + 2];
                byte Attr = Dn[Offset + 3];
                bool HasDown = (Flags & HpfsFormat.FlagDown) != 0;
                uint DownPtr = 0;
                if (HasDown)
                {
                    if (Size < 36)
                    {
                        IsComplete = false;
                        break;
                    }
                    DownPtr = HpfsFormat.ReadU32(Dn, Offset + Size - 4);
                }
                if (HasDown)
                    WalkDnode(Dir, DownPtr, Visited, DirDepth, TreeDepth + 1);

                bool IsEnd = (Flags & HpfsFormat.FlagLast) != 0;
                bool IsSpecial = (Flags & HpfsFormat.FlagFirst) != 0;
                if (!IsEnd && !IsSpecial)
                    ProcessDirEntry(Dir, Dn, Offset, Attr, DirDepth);
                else if (IsSpecial && !Dir.SpecialSeen)
                {
                    Dir.SpecialSeen = true;
                    Dir.SpecialModified = ToDateTime(HpfsFormat.ReadU32(Dn, Offset + 8));
                    Dir.SpecialCreated = ToDateTime(HpfsFormat.ReadU32(Dn, Offset + 20));
                }

                if (IsEnd)
                    break;
                Offset += Size;
            }
        }

        private void ProcessDirEntry(Node Dir, byte[] Dn, int Offset, byte EntryAttr, int DirDepth)
        {
            byte NameLen = Dn[Offset + 30];
            int Size = HpfsFormat.ReadU16(Dn, Offset);
            int MaxName = Size - HpfsFormat.DirentHeaderSize - (((Dn[Offset + 2] & HpfsFormat.FlagDown) != 0) ? 4 : 0);
            if ((NameLen == 0) || (NameLen > MaxName) || (NameLen > 254))
            {
                IsComplete = false;
                return;
            }
            byte[] NameBytes = new byte[NameLen];
            Buffer.BlockCopy(Dn, Offset + HpfsFormat.DirentHeaderSize, NameBytes, 0, NameLen);
            string Name = HpfsFormat.DecodeName(NameBytes);

            uint FnodeLba = HpfsFormat.ReadU32(Dn, Offset + 4);
            uint FileLen = HpfsFormat.ReadU32(Dn, Offset + 12);
            DateTime Modified = ToDateTime(HpfsFormat.ReadU32(Dn, Offset + 8));
            DateTime Created = ToDateTime(HpfsFormat.ReadU32(Dn, Offset + 20));
            bool EntryIsDir = (EntryAttr & HpfsFormat.AttrDirectory) != 0;

            byte[] Fnode = ReadSector(FnodeLba);
            if ((Fnode == null) || (HpfsFormat.ReadU32(Fnode, 0) != HpfsFormat.FnodeMagic))
            {
                IsComplete = false;
                return;
            }

            var Child = new Node
            {
                Name = Name,
                Parent = Dir,
                Path = Dir.Path.Length == 0 ? Name : Dir.Path + "/" + Name,
                FnodeLba = FnodeLba,
                Created = Created,
                Modified = Modified
            };
            ApplyFnodeMetadata(Child, Fnode, EntryIsDir, EntryAttr, FileLen, Created, Modified);
            if (Child.IsDirectory)
                Child.RootDnodeLba = HpfsFormat.ReadU32(Fnode, 0x48);

            Dir.Children.Add(Child);
            if (Nodes.ContainsKey(Child.Path))
                IsComplete = false;
            Nodes[Child.Path] = Child;

            if (Child.IsDirectory)
            {
                if (Child.RootDnodeLba == 0)
                    IsComplete = false;
                else
                    WalkDirectory(Child, DirDepth + 1);
            }
        }

        private void ApplyFnodeMetadata(Node Node, byte[] Fnode, bool EntryIsDir, byte EntryAttr,
            uint FallbackFileSize, DateTime EntryCreated, DateTime EntryModified)
        {
            ushort Flags = HpfsFormat.ReadU16(Fnode, 0x36);
            bool FnodeIsDir = (Flags & HpfsFormat.FnodeFlagDirectory) != 0;
            Node.IsDirectory = FnodeIsDir || EntryIsDir;

            Dictionary<string, byte[]> Eas = ReadFnodeEas(Fnode);
            uint Uid = 0;
            uint Gid = 0;
            if (Eas.TryGetValue("UID", out byte[] RawUid) && (RawUid.Length >= 2))
                Uid = HpfsFormat.ReadU16(RawUid, 0);
            if (Eas.TryGetValue("GID", out byte[] RawGid) && (RawGid.Length >= 2))
                Gid = HpfsFormat.ReadU16(RawGid, 0);
            Node.User = Uid;
            Node.Group = Gid;

            var Extra = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var Pair in Eas)
            {
                switch (Pair.Key)
                {
                    case "UID":
                    case "GID":
                    case "MODE":
                    case "SYMLINK":
                    case "DEV":
                        break;
                    default:
                        Extra[Pair.Key] = Pair.Value;
                        break;
                }
            }
            if (Extra.Count > 0)
                Node.Xattrs = Extra;

            if (Eas.TryGetValue("SYMLINK", out byte[] LinkValue))
            {
                Node.Type = FilesystemItemType.SymLink;
                Node.Perm = 0x1FF;
                Node.SymlinkTarget = HpfsFormat.DecodeName(LinkValue);
                Node.Size = (uint)LinkValue.Length;
                return;
            }

            if (Eas.TryGetValue("MODE", out byte[] RawMode) && (RawMode.Length >= 2))
            {
                ushort FullMode = HpfsFormat.ReadU16(RawMode, 0);
                Node.Perm = (uint)(FullMode & 0xFFF);
                if (Node.IsDirectory)
                    Node.Type = FilesystemItemType.Directory;
                else
                {
                    switch (FullMode & 0xF000)
                    {
                        case HpfsFormat.TypeChar:
                            Node.Type = FilesystemItemType.Character;
                            break;
                        case HpfsFormat.TypeBlock:
                            Node.Type = FilesystemItemType.Block;
                            break;
                        case HpfsFormat.TypeFifo:
                            Node.Type = FilesystemItemType.Fifo;
                            break;
                        case HpfsFormat.TypeSocket:
                            Node.Type = FilesystemItemType.Socket;
                            break;
                        case HpfsFormat.TypeSymLink:
                            Node.Type = FilesystemItemType.SymLink;
                            break;
                        default:
                            Node.Type = FilesystemItemType.File;
                            break;
                    }
                }
            }
            else
            {
                Node.Type = Node.IsDirectory ? FilesystemItemType.Directory : FilesystemItemType.File;
                Node.Perm = Node.IsDirectory ? 0x1EDu : 0x1A4u;
                if ((EntryAttr & HpfsFormat.AttrReadOnly) != 0)
                    Node.Perm &= ~0x92u; // clear write bits 0222
            }

            if (Node.Type == FilesystemItemType.SymLink)
            {
                Node.Perm = 0x1FF;
                Node.SymlinkTarget = "";
                return;
            }

            if ((Node.Type == FilesystemItemType.Character) || (Node.Type == FilesystemItemType.Block))
            {
                if (Eas.TryGetValue("DEV", out byte[] RawDev) && (RawDev.Length >= 4))
                    HpfsFormat.UnixToDevice(HpfsFormat.ReadU32(RawDev, 0), out Node.DeviceMajor, out Node.DeviceMinor);
            }

            if (Node.Type == FilesystemItemType.File)
            {
                uint FnodeSize = HpfsFormat.ReadU32(Fnode, 0xA0);
                Node.Size = (FnodeSize != 0) || (FallbackFileSize == 0) ? FnodeSize : FallbackFileSize;
                if (Node.Size > 0)
                    CollectFnodeExtents(Fnode, Node.Extents);
            }
            else if (Node.IsDirectory)
            {
                Node.Size = 0;
            }
            else
            {
                Node.Size = 0;
            }
        }

        private Dictionary<string, byte[]> ReadFnodeEas(byte[] Fnode)
        {
            var Result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            ushort EaSizeS = HpfsFormat.ReadU16(Fnode, 0x34);
            uint EaSizeL = HpfsFormat.ReadU32(Fnode, 0x2C);
            uint EaSecno = HpfsFormat.ReadU32(Fnode, 0x30);
            ushort Flags = HpfsFormat.ReadU16(Fnode, 0x36);
            ushort EaOffs = HpfsFormat.ReadU16(Fnode, 0xB8);
            ushort AclSizeS = HpfsFormat.ReadU16(Fnode, 0x28);

            if (EaSizeS != 0)
            {
                int Start = EaOffs + AclSizeS;
                if ((Start < 0) || (Start + EaSizeS > Fnode.Length))
                {
                    IsComplete = false;
                    return Result;
                }
                ParseEaList(Fnode, Start, EaSizeS, Result);
            }
            else if ((EaSizeL != 0) && (EaSecno != 0))
            {
                if (EaSizeL > Int32.MaxValue)
                {
                    IsComplete = false;
                    return Result;
                }
                var Extents = new List<Extent>();
                if ((Flags & HpfsFormat.FnodeFlagEaAnode) != 0)
                    CollectAnodeExtents(EaSecno, Extents, new HashSet<uint>(), 0);
                else
                    Extents.Add(new Extent { FileSector = 0, Length = (EaSizeL + 511) / 512, DiskSector = EaSecno });
                byte[] List = ReadExtentData(Extents, EaSizeL);
                if (List != null)
                    ParseEaList(List, 0, (int)EaSizeL, Result);
            }
            return Result;
        }

        private void ParseEaList(byte[] Buffer, int Offset, int Length, Dictionary<string, byte[]> Result)
        {
            int Pos = 0;
            while (Pos < Length)
            {
                if (Pos + 4 > Length)
                {
                    IsComplete = false;
                    break;
                }
                byte Flags = Buffer[Offset + Pos];
                int NameLen = Buffer[Offset + Pos + 1];
                int ValueLen = HpfsFormat.ReadU16(Buffer, Offset + Pos + 2);
                int RecordSize = 5 + NameLen + ValueLen;
                if ((Pos + RecordSize > Length) || (Offset + Pos + 4 + NameLen >= Buffer.Length))
                {
                    IsComplete = false;
                    break;
                }
                string Key = Encoding.UTF8.GetString(Buffer, Offset + Pos + 4, NameLen);
                byte[] Value;
                if ((Flags & HpfsFormat.EaFlagIndirect) != 0)
                {
                    if (ValueLen != 8)
                    {
                        IsComplete = false;
                        break;
                    }
                    int ValueOff = Offset + Pos + 4 + NameLen + 1;
                    uint RealLen = HpfsFormat.ReadU32(Buffer, ValueOff);
                    uint Secno = HpfsFormat.ReadU32(Buffer, ValueOff + 4);
                    if ((RealLen > Int32.MaxValue) || (Secno == 0))
                    {
                        IsComplete = false;
                        Pos += RecordSize;
                        continue;
                    }
                    var Extents = new List<Extent>();
                    if ((Flags & HpfsFormat.EaFlagAnode) != 0)
                        CollectAnodeExtents(Secno, Extents, new HashSet<uint>(), 0);
                    else
                        Extents.Add(new Extent { FileSector = 0, Length = (RealLen + 511) / 512, DiskSector = Secno });
                    Value = ReadExtentData(Extents, RealLen) ?? Array.Empty<byte>();
                }
                else
                {
                    Value = new byte[ValueLen];
                    int ValueOff = Offset + Pos + 4 + NameLen + 1;
                    System.Buffer.BlockCopy(Buffer, ValueOff, Value, 0, ValueLen);
                }
                if (!Result.ContainsKey(Key))
                    Result[Key] = Value;
                Pos += RecordSize;
            }
        }

        private void CollectFnodeExtents(byte[] Fnode, List<Extent> Result)
        {
            byte Flags = Fnode[0x38];
            int Used = Fnode[0x3D];
            if ((Flags & HpfsFormat.BtreeFlagInternal) != 0)
            {
                if (Used > 12)
                {
                    IsComplete = false;
                    Used = 12;
                }
                for (int I = 0; I < Used; I++)
                {
                    uint Down = HpfsFormat.ReadU32(Fnode, 0x40 + I * 8 + 4);
                    CollectAnodeExtents(Down, Result, new HashSet<uint>(), 0);
                }
            }
            else
            {
                if (Used > 8)
                {
                    IsComplete = false;
                    Used = 8;
                }
                for (int I = 0; I < Used; I++)
                    AddExtent(Fnode, 0x40 + I * 12, Result);
            }
        }

        private void CollectAnodeExtents(uint Lba, List<Extent> Result, HashSet<uint> Visited, int Depth)
        {
            if ((Depth > 8) || !Visited.Add(Lba))
            {
                IsComplete = false;
                return;
            }
            byte[] Anode = ReadSector(Lba);
            if ((Anode == null) || (HpfsFormat.ReadU32(Anode, 0) != HpfsFormat.AnodeMagic))
            {
                IsComplete = false;
                return;
            }
            byte Flags = Anode[0x0C];
            int Used = Anode[0x11];
            if ((Flags & HpfsFormat.BtreeFlagInternal) != 0)
            {
                if (Used > 60)
                {
                    IsComplete = false;
                    Used = 60;
                }
                for (int I = 0; I < Used; I++)
                {
                    uint Down = HpfsFormat.ReadU32(Anode, 0x14 + I * 8 + 4);
                    CollectAnodeExtents(Down, Result, Visited, Depth + 1);
                }
            }
            else
            {
                if (Used > 40)
                {
                    IsComplete = false;
                    Used = 40;
                }
                for (int I = 0; I < Used; I++)
                    AddExtent(Anode, 0x14 + I * 12, Result);
            }
            Visited.Remove(Lba);
        }

        private void AddExtent(byte[] Buffer, int Offset, List<Extent> Result)
        {
            uint FileSec = HpfsFormat.ReadU32(Buffer, Offset);
            uint Length = HpfsFormat.ReadU32(Buffer, Offset + 4);
            uint DiskSec = HpfsFormat.ReadU32(Buffer, Offset + 8);
            if ((Length == 0) || ((long)DiskSec + Length > TotalSectors))
            {
                if (Length != 0)
                    IsComplete = false;
                return;
            }
            Result.Add(new Extent { FileSector = FileSec, Length = Length, DiskSector = DiskSec });
        }

        private byte[] ReadExtentData(List<Extent> Extents, uint Length)
        {
            if (Length == 0)
                return Array.Empty<byte>();
            if (Length > Int32.MaxValue)
            {
                IsComplete = false;
                return null;
            }
            byte[] Result = new byte[(int)Length];
            long NeededSectors = ((long)Length + 511) / 512;
            var Sorted = new List<Extent>(Extents);
            Sorted.Sort((A, B) => A.FileSector.CompareTo(B.FileSector));
            foreach (Extent E in Sorted)
            {
                for (uint I = 0; I < E.Length; I++)
                {
                    long FileSec = (long)E.FileSector + I;
                    if ((FileSec < 0) || (FileSec >= NeededSectors))
                        continue;
                    long Offset = FileSec * 512;
                    int Count = (int)Math.Min(512, (long)Result.Length - Offset);
                    if (Count <= 0)
                        continue;
                    if (Count == 512)
                        ReadSector(E.DiskSector + I, Result, (int)Offset);
                    else
                    {
                        byte[] Temp = new byte[512];
                        if (ReadSector(E.DiskSector + I, Temp, 0))
                            Buffer.BlockCopy(Temp, 0, Result, (int)Offset, Count);
                    }
                }
            }
            return Result;
        }

        private byte[] ReadNodeContent(Node Node)
        {
            if ((Node == null) || (Node.Type != FilesystemItemType.File))
                return null;
            if (Node.Size == 0)
                return Array.Empty<byte>();
            if (Node.Size > Int32.MaxValue)
            {
                IsComplete = false;
                return null;
            }
            return ReadExtentData(Node.Extents, Node.Size) ?? Array.Empty<byte>();
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || !Dir.IsDirectory)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (Node Child in Dir.Children)
            {
                uint EntrySize = (Child.Type == FilesystemItemType.File) ? Child.Size : 0;
                if (Child.Type == FilesystemItemType.SymLink)
                    EntrySize = Child.Size;
                var Entry = new FilesystemEntry(Child.Type, Child.Path, Child.User, Child.Group,
                    Child.Perm, EntrySize)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = Child.FnodeLba,
                    LinkCount = 1
                };
                if (Child.Xattrs != null)
                    Entry.Xattrs = new Dictionary<string, byte[]>(Child.Xattrs, StringComparer.Ordinal);
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            return ReadNodeContent(Resolve(Path));
        }

        public string ReadLink(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.SymLink))
                return null;
            return Node.SymlinkTarget;
        }

        public DeviceInfo ReadDevice(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) ||
                ((Node.Type != FilesystemItemType.Character) && (Node.Type != FilesystemItemType.Block)))
                return null;
            return new DeviceInfo(Node.DeviceMajor, Node.DeviceMinor);
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.User;
            Group = Root.Group;
            Mode = Root.Perm;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || !Node.IsDirectory)
                return null;
            return "hpfs:" + Node.FnodeLba.ToString();
        }
    }
}
