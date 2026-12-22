using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only DragonFly BSD HAMMER (HAMMER1) reader, single volume.
    /// </summary>
    public sealed class Hammer1Reader : IFilesystemReader, IReadCompleteness, IRootFsInfo, IDirectoryIdentity
    {
        private sealed class HRec
        {
            public Hammer1BaseElm Base;
            public ulong DataOffset;
            public int DataLen;
            public uint DataCrc;
        }

        private sealed class InodeRec
        {
            public Hammer1BaseElm Base;
            public Hammer1InodeData Inode;
            public ulong CreateTid;
        }

        private sealed class DirRec
        {
            public string Name;
            public long ChildId;
            public byte ObjType;
            public ulong CreateTid;
        }

        private sealed class DataRec
        {
            public long Start;
            public int Len;
            public ulong DataOffset;
            public uint DataCrc;
            public ulong CreateTid;
        }

        private sealed class FixRec
        {
            public int Len;
            public ulong DataOffset;
            public uint DataCrc;
            public ulong CreateTid;
        }

        private sealed class RNode
        {
            public string Name;
            public string Path;
            public long ObjId;
            public Hammer1InodeData Inode;
            public bool IsDir;
            public uint LinkCount;
            public List<RNode> Children = new List<RNode>();
        }

        private readonly IRandomAccessStore Store;
        private readonly long ImageLength;
        private readonly Hammer1VolumeHeader Vol;
        private readonly ulong RootOffset;
        private readonly Dictionary<long, InodeRec> Inodes = new Dictionary<long, InodeRec>();
        private readonly Dictionary<long, List<DirRec>> DirRecs = new Dictionary<long, List<DirRec>>();
        private readonly Dictionary<long, List<DataRec>> DataRecs = new Dictionary<long, List<DataRec>>();
        private readonly Dictionary<long, FixRec> FixRecs = new Dictionary<long, FixRec>();
        private readonly Dictionary<long, int> RefCounts = new Dictionary<long, int>();
        private readonly Dictionary<long, byte[]> ContentCache = new Dictionary<long, byte[]>();
        private readonly Dictionary<string, RNode> NodeByPath = new Dictionary<string, RNode>(StringComparer.Ordinal);
        private readonly HashSet<long> VisitedDirs = new HashSet<long>();
        private readonly HashSet<ulong> SeenNodes = new HashSet<ulong>();
        private readonly HashSet<long> SeenFileData = new HashSet<long>();
        private string PfsLabel = "";
        private string VolumeLabel;
        private RNode RootNode;
        private bool Complete = true;

        public bool IsComplete => Complete;
        public string VolumeName => !String.IsNullOrEmpty(PfsLabel) ? PfsLabel :
            (!String.IsNullOrEmpty(VolumeLabel) ? VolumeLabel : "HAMMER1");
        public long VolumeBytes => Vol.BufEnd;
        public int BlockSizeBytes => Hammer1Format.BufSize;
        public uint StructureVersion => Vol.Version;
        public ulong NextTid => Vol.NextTid;
        public bool IsVersion7 => Vol.Version >= 7;

        public Hammer1Reader(byte[] Data) : this(new ImageData(Data))
        {
        }

        public Hammer1Reader(ImageData Data)
        {
            if (Data == null)
                throw new InvalidOperationException("HAMMER1: no image data");
            Store = Data.ToStore();
            ImageLength = Store.Length;
            if (ImageLength < Hammer1Format.VolumeHeaderSize + 8)
                throw new InvalidOperationException("HAMMER1: image is too small");
            byte[] Raw = ReadBytesExact(0, Hammer1Format.BufSize, false);
            Vol = Hammer1VolumeHeader.Parse(Raw);
            if (Vol == null)
                throw new InvalidOperationException("HAMMER1: bad volume signature");
            if (Vol.Version < 1 || Vol.Version > 7)
                throw new InvalidOperationException("HAMMER1: unsupported volume version " + Vol.Version);
            if (!Vol.FsTypeMatches())
                throw new InvalidOperationException("HAMMER1: unexpected filesystem type UUID");
            if (Vol.VolNo != 0 || Vol.BufBeg < 0 || Vol.BufEnd <= Vol.BufBeg ||
                Vol.BufEnd > ImageLength + Hammer1Format.BufSize)
                throw new InvalidOperationException("HAMMER1: invalid volume geometry");
            if (!Vol.IsValidCrc())
                Complete = false;
            VolumeLabel = Vol.Label;
            RootOffset = Vol.BtreeRoot;
            if ((RootOffset >> 60) != (ulong)Hammer1Format.ZoneBtree || RootOffset == 0)
                throw new InvalidOperationException("HAMMER1: invalid B-tree root offset");

            ParseBTree(RootOffset, 0, true);
            BuildIndex();
            BuildTree();
        }

        public static bool IsHammer1(ImageData Data)
        {
            if (Data == null || Data.Length < 8)
                return false;
            try
            {
                byte[] B = Data.ReadArray(0, 8);
                return Hammer1Format.ReadU64(B, 0) == Hammer1Format.VolumeSignature;
            }
            catch
            {
                return false;
            }
        }

        private bool TryReadRaw(long Offset, int Count, out byte[] Buf)
        {
            Buf = null;
            if (Offset < 0 || Count < 0 || Offset + Count > ImageLength)
                return false;
            try
            {
                Buf = new byte[Count];
                Store.Read(Offset, Buf, 0, Count);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private byte[] ReadBytesExact(long Offset, int Count, bool NulOnFail)
        {
            if (!TryReadRaw(Offset, Count, out byte[] B))
            {
                if (NulOnFail)
                    return null;
                throw new InvalidOperationException("HAMMER1: read outside image");
            }
            return B;
        }

        private bool TryReadDirect(ulong Offset, int Count, out byte[] Buf)
        {
            Buf = null;
            int Zone = Hammer1Format.DecodeZone(Offset);
            if (Zone != Hammer1Format.ZoneRawBuffer && (Zone < Hammer1Format.ZoneBtree || Zone > Hammer1Format.ZoneSmallData))
                return false;
            if (Count < 0)
                return false;
            long Phys = Vol.BufBeg + Hammer1Format.ShortOffset(Offset);
            if (!TryReadRaw(Phys, Count, out Buf))
            {
                Complete = false;
                return false;
            }
            return true;
        }

        private void ParseBTree(ulong NodeOffset, int Depth, bool IsRoot = false)
        {
            if (Depth > 32 || SeenNodes.Contains(NodeOffset))
            {
                Complete = false;
                if (IsRoot)
                    throw new InvalidOperationException("HAMMER1: B-tree loop or too deep");
                return;
            }
            SeenNodes.Add(NodeOffset);
            if (!TryReadDirect(NodeOffset, Hammer1Format.BtreeNodeSize, out byte[] Node))
            {
                if (IsRoot)
                    throw new InvalidOperationException("HAMMER1: B-tree root unreadable");
                return;
            }
            uint Stored = Hammer1Format.ReadU32(Node, 0);
            uint Calc = Hammer1Format.BtreeCrc(Vol.Version, Node);
            if (Stored != Calc)
            {
                Complete = false;
                if (IsRoot)
                    throw new InvalidOperationException("HAMMER1: bad B-tree root CRC");
                return;
            }
            long Parent = Hammer1Format.ReadI64(Node, 8);
            int Count = Hammer1Format.ReadI32(Node, 16);
            byte Type = Node[20];
            if (Type == Hammer1Format.BtreeTypeLeaf)
            {
                if (Count < 0 || Count > Hammer1Format.BtreeLeafElms)
                {
                    Complete = false;
                    if (IsRoot)
                        throw new InvalidOperationException("HAMMER1: bad B-tree leaf count");
                    return;
                }
                for (int I = 0; I < Count; I++)
                {
                    var E = Hammer1LeafElm.Parse(Node, 64 + I * 64);
                    if (E.Base.BType != Hammer1Format.BtreeTypeRecord)
                    {
                        Complete = false;
                        continue;
                    }
                    if (E.Base.DeleteTid != 0)
                        continue;
                    int Pfs = (int)((E.Base.Localization & Hammer1Format.LocPfsMask) >> 16);
                    if (Pfs != 0)
                        continue;
                    var R = new HRec
                    {
                        Base = E.Base,
                        DataOffset = E.DataOffset,
                        DataLen = E.DataLen,
                        DataCrc = E.DataCrc
                    };
                    AddLeafRecord(R);
                }
            }
            else if (Type == Hammer1Format.BtreeTypeInternal)
            {
                if (Count < 0 || Count > Hammer1Format.BtreeIntElms)
                {
                    Complete = false;
                    if (IsRoot)
                        throw new InvalidOperationException("HAMMER1: bad B-tree internal count");
                    return;
                }
                for (int I = 0; I < Count; I++)
                {
                    var E = Hammer1InternalElm.Parse(Node, 64 + I * 64);
                    if (E.SubtreeOffset == 0)
                    {
                        Complete = false;
                        continue;
                    }
                    ParseBTree(E.SubtreeOffset, Depth + 1, false);
                }
            }
            else
            {
                Complete = false;
                if (IsRoot)
                    throw new InvalidOperationException("HAMMER1: bad B-tree node type");
            }
        }

        private void AddLeafRecord(HRec R)
        {
            switch (R.Base.RecType)
            {
                case Hammer1Format.RectypeInode:
                    {
                        if (!TryGetRecordData(R, out byte[] Data))
                            return;
                        if (Data.Length != Hammer1Format.InodeDataSize)
                        {
                            Complete = false;
                            return;
                        }
                        var Rec = new InodeRec
                        {
                            Base = R.Base,
                            Inode = Hammer1InodeData.Parse(Data, 0),
                            CreateTid = R.Base.CreateTid
                        };
                        if (!Inodes.TryGetValue(R.Base.ObjId, out InodeRec Old) || Old.CreateTid <= Rec.CreateTid)
                            Inodes[R.Base.ObjId] = Rec;
                        break;
                    }
                case Hammer1Format.RectypeDirentry:
                    {
                        if (!TryGetRecordData(R, out byte[] Data))
                            return;
                        if (Data.Length < 16)
                        {
                            Complete = false;
                            return;
                        }
                        long ChildId = Hammer1Format.ReadI64(Data, 0);
                        int NameLen = Data.Length - 16;
                        byte[] NB = new byte[NameLen];
                        Buffer.BlockCopy(Data, 16, NB, 0, NameLen);
                        string Name = Encoding.UTF8.GetString(NB);
                        if (String.IsNullOrEmpty(Name) || Name == "." || Name == ".." ||
                            Name.IndexOf('/') >= 0 || Name.IndexOf('\0') >= 0)
                        {
                            Complete = false;
                            return;
                        }
                        if (!DirRecs.TryGetValue(R.Base.ObjId, out List<DirRec> List))
                        {
                            List = new List<DirRec>();
                            DirRecs[R.Base.ObjId] = List;
                        }
                        var DR = new DirRec
                        {
                            Name = Name,
                            ChildId = ChildId,
                            ObjType = R.Base.ObjType,
                            CreateTid = R.Base.CreateTid
                        };
                        // Keep the latest active copy of a colliding record.
                        List.RemoveAll(X => X.Name == Name && X.ChildId == ChildId && X.CreateTid <= DR.CreateTid);
                        List.Add(DR);
                        break;
                    }
                case Hammer1Format.RectypeData:
                    {
                        if (R.DataLen <= 0)
                        {
                            Complete = false;
                            return;
                        }
                        long Start = R.Base.Key - R.DataLen;
                        if (Start < 0)
                        {
                            Complete = false;
                            return;
                        }
                        if (!DataRecs.TryGetValue(R.Base.ObjId, out List<DataRec> List))
                        {
                            List = new List<DataRec>();
                            DataRecs[R.Base.ObjId] = List;
                        }
                        List.Add(new DataRec
                        {
                            Start = Start,
                            Len = R.DataLen,
                            DataOffset = R.DataOffset,
                            DataCrc = R.DataCrc,
                            CreateTid = R.Base.CreateTid
                        });
                        break;
                    }
                case Hammer1Format.RectypeFix:
                    {
                        if (R.Base.Key != Hammer1Format.FixKeySymlink)
                            return;
                        if (R.DataLen <= 0)
                        {
                            Complete = false;
                            return;
                        }
                        if (!FixRecs.TryGetValue(R.Base.ObjId, out FixRec Old) || Old.CreateTid <= R.Base.CreateTid)
                        {
                            FixRecs[R.Base.ObjId] = new FixRec
                            {
                                Len = R.DataLen,
                                DataOffset = R.DataOffset,
                                DataCrc = R.DataCrc,
                                CreateTid = R.Base.CreateTid
                            };
                        }
                        break;
                    }
                case Hammer1Format.RectypePfs:
                    {
                        if (R.Base.Key != 0)
                            return;
                        if (!TryGetRecordData(R, out byte[] Data) || Data.Length < Hammer1Format.PseudoFsDataSize)
                            return;
                        var P = Hammer1PfsData.Parse(Data, 0);
                        if (!String.IsNullOrEmpty(P.Label))
                            PfsLabel = P.Label;
                        break;
                    }
                default:
                    break;
            }
        }

        private bool TryGetRecordData(HRec R, out byte[] Data)
        {
            Data = null;
            if (R.DataOffset == 0 || R.DataLen <= 0)
            {
                Complete = false;
                return false;
            }
            if (!TryReadDirect(R.DataOffset, R.DataLen, out Data))
                return false;
            uint Crc = R.Base.RecType == Hammer1Format.RectypeInode
                ? Hammer1Format.InodeCrc(Vol.Version, Data, 0)
                : Hammer1Format.DataCrc(Vol.Version, Data, 0, R.DataLen);
            if (Crc != R.DataCrc)
            {
                Complete = false;
                // Return the raw bytes anyway so a damaged image can still be inspected.
            }
            return true;
        }

        private void BuildIndex()
        {
            if (!Inodes.TryGetValue(1, out InodeRec RootIno) || RootIno.Inode.ObjType != Hammer1Format.ObjDirectory)
                throw new InvalidOperationException("HAMMER1: root inode missing");
            foreach (var L in DirRecs.Values)
            {
                foreach (var D in L)
                {
                    RefCounts.TryGetValue(D.ChildId, out int Cnt);
                    RefCounts[D.ChildId] = Cnt + 1;
                }
            }
        }

        private void BuildTree()
        {
            InodeRec RootIno = Inodes[1];
            RootNode = new RNode
            {
                Name = "",
                Path = "",
                ObjId = 1,
                Inode = RootIno.Inode,
                IsDir = true,
                LinkCount = 1
            };
            NodeByPath[""] = RootNode;
            VisitedDirs.Add(1);
            BuildDirectory(RootNode, 0);
        }

        private void BuildDirectory(RNode Dir, int Depth)
        {
            if (Depth > 64)
            {
                Complete = false;
                return;
            }
            if (!DirRecs.TryGetValue(Dir.ObjId, out List<DirRec> List))
                return;
            var Unique = new Dictionary<string, DirRec>(StringComparer.Ordinal);
            foreach (var D in List)
            {
                if (!Unique.TryGetValue(D.Name, out DirRec Old) || Old.CreateTid <= D.CreateTid)
                    Unique[D.Name] = D;
            }
            foreach (var D in Unique.Values.OrderBy(X => X.Name, StringComparer.Ordinal))
            {
                if (!Inodes.TryGetValue(D.ChildId, out InodeRec Child))
                {
                    Complete = false;
                    continue;
                }
                string Path = Dir.Path.Length == 0 ? D.Name : Dir.Path + "/" + D.Name;
                if (NodeByPath.ContainsKey(Path))
                {
                    Complete = false;
                    continue;
                }
                var Node = new RNode
                {
                    Name = D.Name,
                    Path = Path,
                    ObjId = D.ChildId,
                    Inode = Child.Inode,
                    IsDir = Child.Inode.ObjType == Hammer1Format.ObjDirectory
                };
                uint Refs = RefCounts.TryGetValue(D.ChildId, out int Cnt) ? (uint)Math.Max(1, Cnt) : 1u;
                uint NLinks = (uint)Math.Min(Child.Inode.NLinks, UInt32.MaxValue);
                Node.LinkCount = Node.IsDir ? 1u : Math.Max(1u, Refs > 1 ? Refs : NLinks);
                Dir.Children.Add(Node);
                NodeByPath[Path] = Node;
                if (Node.IsDir)
                {
                    if (!VisitedDirs.Add(D.ChildId))
                    {
                        Complete = false;
                        continue;
                    }
                    BuildDirectory(Node, Depth + 1);
                }
            }
        }

        private FilesystemItemType MapType(Hammer1InodeData Inode)
        {
            switch (Inode.ObjType)
            {
                case Hammer1Format.ObjDirectory: return FilesystemItemType.Directory;
                case Hammer1Format.ObjRegFile: return FilesystemItemType.File;
                case Hammer1Format.ObjSoftLink: return FilesystemItemType.SymLink;
                case Hammer1Format.ObjCharDev: return FilesystemItemType.Character;
                case Hammer1Format.ObjBlockDev: return FilesystemItemType.Block;
                case Hammer1Format.ObjFifo: return FilesystemItemType.Fifo;
                case Hammer1Format.ObjSocket: return FilesystemItemType.Socket;
                default:
                    Complete = false;
                    return FilesystemItemType.Unknown;
            }
        }

        private FilesystemEntry MakeEntry(RNode Node)
        {
            Hammer1InodeData I = Node.Inode;
            FilesystemItemType Type = MapType(I);
            uint Size = 0;
            if (Type == FilesystemItemType.File || Type == FilesystemItemType.SymLink)
                Size = (uint)Math.Min(I.Size, UInt32.MaxValue);
            var E = new FilesystemEntry(Type, Node.Path, I.User, I.Group, (uint)(I.Mode & 0xFFF), Size)
            {
                InodeId = (ulong)Node.ObjId,
                LinkCount = Node.LinkCount,
                Modified = Hammer1Format.FromMicros(I.MTime)
            };
            if (E.Modified == DateTime.MinValue)
                E.Modified = Hammer1Format.FromMicros(I.CTime);
            return E;
        }

        private RNode FindNode(string Path)
        {
            if (String.IsNullOrEmpty(Path))
                return null;
            string Norm = NormalizePath(Path);
            NodeByPath.TryGetValue(Norm, out RNode N);
            return N;
        }

        private static string NormalizePath(string Path)
        {
            if (String.IsNullOrEmpty(Path))
                return "";
            var Parts = new List<string>();
            foreach (string P in Path.Split('/'))
            {
                if (String.IsNullOrEmpty(P) || P == ".")
                    continue;
                if (P == "..")
                {
                    if (Parts.Count > 0)
                        Parts.RemoveAt(Parts.Count - 1);
                    continue;
                }
                Parts.Add(P);
            }
            return Parts.Count == 0 ? "" : String.Join("/", Parts);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            RNode N = FindNode(Path);
            if (N == null || !N.IsDir)
                return Array.Empty<FilesystemEntry>();
            var Res = new List<FilesystemEntry>();
            foreach (var C in N.Children)
            {
                if (MapType(C.Inode) == FilesystemItemType.Unknown)
                    continue;
                Res.Add(MakeEntry(C));
            }
            return Res.ToArray();
        }

        private byte[] GetFileData(RNode Node)
        {
            long Id = Node.ObjId;
            if (ContentCache.TryGetValue(Id, out byte[] Cached))
                return Cached;
            Hammer1InodeData I = Node.Inode;
            if (I.Size == 0)
            {
                ContentCache[Id] = Array.Empty<byte>();
                return Array.Empty<byte>();
            }
            if (I.Size > Int32.MaxValue)
            {
                Complete = false;
                return null;
            }
            int Size = (int)I.Size;
            var Result = new byte[Size];
            if (!DataRecs.TryGetValue(Id, out List<DataRec> List))
            {
                Complete = false;
                ContentCache[Id] = Result;
                return Result;
            }
            // Latest create_tid per starting offset.
            var ByStart = new Dictionary<long, DataRec>();
            foreach (var D in List)
            {
                if (!ByStart.TryGetValue(D.Start, out DataRec Old) || Old.CreateTid <= D.CreateTid)
                    ByStart[D.Start] = D;
            }
            foreach (var D in ByStart.Values.OrderBy(X => X.Start))
            {
                if (D.Start >= Size)
                    continue;
                if (D.DataOffset == 0 || D.Len <= 0)
                {
                    Complete = false;
                    continue;
                }
                if (!TryReadDirect(D.DataOffset, D.Len, out byte[] Chunk))
                    continue;
                uint Crc = Hammer1Format.DataCrc(Vol.Version, Chunk, 0, D.Len);
                if (Crc != D.DataCrc)
                    Complete = false;
                int Copy = (int)Math.Min(D.Len, Size - D.Start);
                Buffer.BlockCopy(Chunk, 0, Result, (int)D.Start, Copy);
            }
            ContentCache[Id] = Result;
            return Result;
        }

        public byte[] Read(string Path)
        {
            RNode N = FindNode(Path);
            if (N == null || N.IsDir)
                return null;
            if (MapType(N.Inode) != FilesystemItemType.File)
                return null;
            return GetFileData(N);
        }

        public string ReadLink(string Path)
        {
            RNode N = FindNode(Path);
            if (N == null || MapType(N.Inode) != FilesystemItemType.SymLink)
                return null;
            Hammer1InodeData I = N.Inode;
            byte[] Data;
            if (I.Size <= 24)
            {
                Data = new byte[(int)Math.Min(I.Size, 24)];
                Buffer.BlockCopy(I.ExtSymlink, 0, Data, 0, Data.Length);
            }
            else
            {
                if (!FixRecs.TryGetValue(N.ObjId, out FixRec F))
                {
                    Complete = false;
                    return null;
                }
                if (!TryReadDirect(F.DataOffset, F.Len, out Data))
                    return null;
                uint Crc = Hammer1Format.DataCrc(Vol.Version, Data, 0, F.Len);
                if (Crc != F.DataCrc)
                    Complete = false;
                if ((ulong)Data.Length > I.Size)
                {
                    byte[] Trim = new byte[(int)Math.Min(I.Size, Int32.MaxValue)];
                    Buffer.BlockCopy(Data, 0, Trim, 0, Trim.Length);
                    Data = Trim;
                }
            }
            return Encoding.UTF8.GetString(Data);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            RNode N = FindNode(Path);
            if (N == null)
                return null;
            FilesystemItemType T = MapType(N.Inode);
            if (T != FilesystemItemType.Character && T != FilesystemItemType.Block)
                return null;
            return new DeviceInfo(N.Inode.RMajor, N.Inode.RMinor);
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = RootNode.Inode.User;
            Group = RootNode.Inode.Group;
            Mode = (uint)RootNode.Inode.Mode & 0xFFF;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            RNode N = FindNode(Path);
            if (N == null || !N.IsDir)
                return null;
            return "hammer1:" + N.ObjId.ToString();
        }
    }
}

