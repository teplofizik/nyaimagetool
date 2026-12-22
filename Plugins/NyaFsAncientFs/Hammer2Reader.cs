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
    /// Read-only HAMMER2 (DragonFly BSD) filesystem reader. Works over an
    /// <see cref="ImageData"/> backed by a sparse/random-access store, so an 8 GiB
    /// volume with only a few MiB of data does not need to be materialized.
    /// </summary>
    public sealed class Hammer2Reader : IFilesystemReader, IReadCompleteness, IRootFsInfo, IDirectoryIdentity
    {
        private sealed class PfsInfo
        {
            public string Label;
            public Hammer2Inode Inode;
            public Hammer2Ref Ref;
        }

        private sealed class DirRec
        {
            public string Name;
            public byte[] NameBytes;
            public ulong Inum;
            public byte ObjType;
        }

        private sealed class RNode
        {
            public string Name;
            public string Path;
            public ulong Inum;
            public Hammer2Inode Inode;
            public bool IsDir;
            public uint LinkCount;
            public List<RNode> Children = new List<RNode>();
            public RNode Parent;
        }

        private readonly IRandomAccessStore Store;
        private readonly long ImageLength;
        private readonly Hammer2VolumeHeader Volume;
        private readonly Hammer2Inode SuperRoot;
        private readonly Hammer2Inode RootInode;
        private readonly string SelectedPfsLabel;
        private readonly List<string> PfsLabels = new List<string>();
        private readonly Dictionary<ulong, Hammer2Inode> Inodes = new Dictionary<ulong, Hammer2Inode>();
        private readonly Dictionary<ulong, List<DirRec>> DirLists = new Dictionary<ulong, List<DirRec>>();
        private readonly Dictionary<ulong, int> RefCounts = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, byte[]> ContentCache = new Dictionary<ulong, byte[]>();
        private readonly Dictionary<string, RNode> NodeByPath = new Dictionary<string, RNode>(StringComparer.Ordinal);
        private readonly HashSet<ulong> VisitedDirs = new HashSet<ulong>();
        private bool Complete = true;

        public bool IsComplete => Complete;
        public string VolumeName => String.IsNullOrEmpty(SelectedPfsLabel) ? "HAMMER2" : SelectedPfsLabel;
        public long VolumeBytes => (long)Math.Min(Volume.VolumeSize, (ulong)Int64.MaxValue);
        public long TotalBlocksValue => (long)(Volume.VolumeSize / Hammer2Format.PBlockSize);
        public int BlockSizeBytes => Hammer2Format.PBlockSize;
        public uint StructureVersion => Volume.Version;
        public ulong MirrorTid => Volume.MirrorTid;
        public ulong FreemapTid => Volume.FreemapTid;
        public ulong VolumeSizeValue => Volume.VolumeSize;
        public int PfsCount => PfsLabels.Count;
        public IReadOnlyList<string> PfsLabelList => PfsLabels;

        public Hammer2Reader(byte[] Data) : this(new ImageData(Data))
        {
        }

        public Hammer2Reader(ImageData Data)
        {
            if (Data == null)
                throw new InvalidOperationException("HAMMER2: no image data");
            Store = Data.ToStore();
            ImageLength = Store.Length;
            if (ImageLength < 16)
                throw new InvalidOperationException("HAMMER2: image is too small");

            Volume = FindBestVolume(out int Zone);
            if (Volume == null)
                throw new InvalidOperationException("HAMMER2: no valid volume header");
            if (Volume.Version < 1 || Volume.Version >= 3)
                throw new InvalidOperationException("HAMMER2: unsupported volume version " + Volume.Version);
            if (Volume.VolumeSize < 1024 * 1024)
                throw new InvalidOperationException("HAMMER2: invalid volume size");

            Hammer2Ref SuperRef = null;
            for (int I = 0; I < Hammer2Format.SetCount; I++)
            {
                if ((Volume.SRoot[I] != null) && (Volume.SRoot[I].Type != Hammer2Format.BrefTypeEmpty))
                {
                    SuperRef = Volume.SRoot[I];
                    break;
                }
            }
            if (SuperRef == null)
                throw new InvalidOperationException("HAMMER2: missing super-root reference");
            if (!TryReadInode(SuperRef, out SuperRoot))
                throw new InvalidOperationException("HAMMER2: invalid super-root inode");

            var PfsList = new List<PfsInfo>();
            WalkBlockset(SuperRoot.Data, 0, Ref =>
            {
                if (Ref.Type != Hammer2Format.BrefTypeInode)
                    return;
                if (!TryReadInode(Ref, out Hammer2Inode PfsInode))
                    return;
                if ((PfsInode.OpFlags & Hammer2Format.OpFlagPfsRoot) == 0 &&
                    (Ref.Flags & Hammer2Format.BrefFlagPfsRoot) == 0)
                    return;
                string Label = PfsInode.FilenameString().TrimEnd('\0');
                if (String.IsNullOrEmpty(Label))
                    Label = "PFS" + PfsList.Count.ToString();
                PfsList.Add(new PfsInfo { Label = Label, Inode = PfsInode, Ref = Ref });
                PfsLabels.Add(Label);
            });

            if (PfsList.Count == 0)
                throw new InvalidOperationException("HAMMER2: no PFS found in super-root");

            PfsInfo Selected = PfsList.FirstOrDefault(P => P.Label == "DATA");
            if (Selected == null)
                Selected = PfsList.FirstOrDefault(P => P.Label != "LOCAL");
            if (Selected == null)
                Selected = PfsList[0];
            RootInode = Selected.Inode;
            SelectedPfsLabel = Selected.Label;

            DiscoverTree();
            BuildTree();
        }

        public static bool IsHammer2(ImageData Data)
        {
            if (Data == null || Data.Length < 8)
                return false;
            try
            {
                for (int I = 0; I < Hammer2Format.NumVolhdrs; I++)
                {
                    long Off = I * Hammer2Format.ZoneBytes;
                    if (Off + 8 > Data.Length)
                        continue;
                    byte[] B = Data.ReadArray(Off, 8);
                    if (Hammer2Format.ReadU64(B, 0) == Hammer2Format.VolumeMagic)
                        return true;
                }
            }
            catch
            {
            }
            return false;
        }

        private Hammer2VolumeHeader FindBestVolume(out int BestZone)
        {
            BestZone = -1;
            Hammer2VolumeHeader Best = null;
            for (int I = 0; I < Hammer2Format.NumVolhdrs; I++)
            {
                long Off = I * Hammer2Format.ZoneBytes;
                if (Off + Hammer2Format.VolumeBytes > ImageLength)
                    continue;
                byte[] Raw;
                try
                {
                    Raw = ReadBytes(Off, Hammer2Format.VolumeBytes);
                }
                catch
                {
                    continue;
                }
                var V = Hammer2VolumeHeader.Parse(Raw, I);
                if (V == null || V.Magic != Hammer2Format.VolumeMagic)
                    continue;
                if (!V.IsValidChecksums())
                    continue;
                if ((Best == null) || (V.MirrorTid > Best.MirrorTid))
                {
                    Best = V;
                    BestZone = I;
                }
            }
            return Best;
        }

        private bool TryReadRaw(long Offset, int Count, out byte[] Buffer)
        {
            Buffer = null;
            if ((Offset < 0) || (Count < 0) || (Offset + Count > ImageLength))
                return false;
            try
            {
                Buffer = new byte[Count];
                Store.Read(Offset, Buffer, 0, Count);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private byte[] ReadBytes(long Offset, int Count)
        {
            if (!TryReadRaw(Offset, Count, out byte[] Buf))
                throw new InvalidOperationException("HAMMER2: read outside image");
            return Buf;
        }

        private bool TryReadInode(Hammer2Ref Ref, out Hammer2Inode Inode)
        {
            Inode = null;
            if (Ref.Type != Hammer2Format.BrefTypeInode || Ref.DataOff == 0)
                return false;
            int Phys = Ref.PhysicalSize;
            if ((Phys < Hammer2Format.InodeBytes) || (Phys > Hammer2Format.PBlockSize))
                return false;
            if (!TryReadRaw(Ref.PhysicalOffset, Phys, out byte[] Buf))
                return false;
            if (!Hammer2Format.VerifyCheck(Ref, Buf, 0, Phys))
            {
                Complete = false;
                return false;
            }
            Inode = Hammer2Inode.Parse(Buf, 0);
            return true;
        }

        private void MarkIncomplete() => Complete = false;

        private void WalkBlockset(byte[] Container, int Depth, Action<Hammer2Ref> OnLeaf)
        {
            if (Container == null || Depth > 32)
            {
                MarkIncomplete();
                return;
            }
            int Count = Math.Min(Hammer2Format.SetCount, Container.Length / Hammer2Format.BlockRefBytes);
            var SeenIndirect = new HashSet<long>();
            for (int I = 0; I < Count; I++)
                WalkRef(Hammer2Ref.Parse(Container, I * Hammer2Format.BlockRefBytes), Depth, SeenIndirect, OnLeaf);
        }

        private void WalkRef(Hammer2Ref Ref, int Depth, HashSet<long> SeenIndirect, Action<Hammer2Ref> OnLeaf)
        {
            if (Ref == null || Ref.Type == Hammer2Format.BrefTypeEmpty)
                return;
            if (Depth > 32)
            {
                MarkIncomplete();
                return;
            }
            if (Ref.Type == Hammer2Format.BrefTypeIndirect)
            {
                long Off = Ref.PhysicalOffset;
                if ((Off == 0) || SeenIndirect.Contains(Off))
                {
                    MarkIncomplete();
                    return;
                }
                int Phys = Ref.PhysicalSize;
                if ((Phys < Hammer2Format.BlockRefBytes) || ((Phys % Hammer2Format.BlockRefBytes) != 0) ||
                    (Phys > Hammer2Format.PBlockSize))
                {
                    MarkIncomplete();
                    return;
                }
                if (!TryReadRaw(Off, Phys, out byte[] Buf))
                {
                    MarkIncomplete();
                    return;
                }
                if (!Hammer2Format.VerifyCheck(Ref, Buf, 0, Phys))
                {
                    MarkIncomplete();
                    return;
                }
                SeenIndirect.Add(Off);
                try
                {
                    int N = Phys / Hammer2Format.BlockRefBytes;
                    for (int I = 0; I < N; I++)
                    {
                        var Child = Hammer2Ref.Parse(Buf, I * Hammer2Format.BlockRefBytes);
                        WalkRef(Child, Depth + 1, SeenIndirect, OnLeaf);
                    }
                }
                finally
                {
                    SeenIndirect.Remove(Off);
                }
                return;
            }
            OnLeaf(Ref);
        }

        private bool TryReadDirentName(Hammer2Ref Ref, DirRec Rec)
        {
            int NameLen = Hammer2Format.ReadU16(Ref.Embed, 8);
            if ((NameLen < 1) || (NameLen > 255))
            {
                MarkIncomplete();
                return false;
            }
            byte[] NameBytes;
            if (NameLen <= 64)
            {
                NameBytes = new byte[NameLen];
                Buffer.BlockCopy(Ref.Check, 0, NameBytes, 0, NameLen);
            }
            else
            {
                if (Ref.DataOff == 0)
                {
                    MarkIncomplete();
                    return false;
                }
                int Phys = Ref.PhysicalSize;
                if (Phys < NameLen || Phys > Hammer2Format.PBlockSize)
                {
                    MarkIncomplete();
                    return false;
                }
                if (!TryReadRaw(Ref.PhysicalOffset, Phys, out byte[] Buf))
                {
                    MarkIncomplete();
                    return false;
                }
                if (!Hammer2Format.VerifyCheck(Ref, Buf, 0, Phys))
                {
                    MarkIncomplete();
                    return false;
                }
                NameBytes = new byte[NameLen];
                Buffer.BlockCopy(Buf, 0, NameBytes, 0, NameLen);
            }
            string Name = Encoding.UTF8.GetString(NameBytes);
            if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == "..") ||
                (Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0))
            {
                MarkIncomplete();
                return false;
            }
            Rec.Name = Name;
            Rec.NameBytes = NameBytes;
            Rec.Inum = Hammer2Format.ReadU64(Ref.Embed, 0);
            Rec.ObjType = Ref.Embed[10];
            return true;
        }

        private void DiscoverTree()
        {
            if (!Inodes.ContainsKey(RootInode.Inum))
                Inodes[RootInode.Inum] = RootInode;
            var Queue = new Queue<ulong>();
            var Queued = new HashSet<ulong>();
            if (RootInode.IsDirectory)
            {
                Queue.Enqueue(RootInode.Inum);
                Queued.Add(RootInode.Inum);
            }

            while (Queue.Count > 0)
            {
                ulong DirInum = Queue.Dequeue();
                if (!Inodes.TryGetValue(DirInum, out Hammer2Inode Dir) || !Dir.IsDirectory)
                    continue;
                var Recs = new List<DirRec>();
                WalkBlockset(Dir.Data, 0, Ref =>
                {
                    if (Ref.Type == Hammer2Format.BrefTypeInode)
                    {
                        if (!TryReadInode(Ref, out Hammer2Inode Child))
                            return;
                        ulong ChildInum = Child.Inum;
                        if (!Inodes.ContainsKey(ChildInum))
                        {
                            Inodes[ChildInum] = Child;
                            if (Child.IsDirectory && Queued.Add(ChildInum))
                                Queue.Enqueue(ChildInum);
                        }
                    }
                    else if (Ref.Type == Hammer2Format.BrefTypeDirent)
                    {
                        var Rec = new DirRec();
                        if (TryReadDirentName(Ref, Rec))
                        {
                            Recs.Add(Rec);
                            RefCounts.TryGetValue(Rec.Inum, out int C);
                            RefCounts[Rec.Inum] = C + 1;
                        }
                    }
                });
                DirLists[DirInum] = Recs;
            }
        }

        private void BuildTree()
        {
            var RootNode = new RNode
            {
                Name = "",
                Path = "",
                Inum = RootInode.Inum,
                Inode = RootInode,
                IsDir = true,
                LinkCount = 1
            };
            NodeByPath[""] = RootNode;
            if (RootInode.IsDirectory)
            {
                VisitedDirs.Add(RootInode.Inum);
                BuildDirectory(RootNode, 0);
            }
        }

        private void BuildDirectory(RNode Dir, int Depth)
        {
            if (Depth > 64)
            {
                MarkIncomplete();
                return;
            }
            if (!DirLists.TryGetValue(Dir.Inum, out List<DirRec> Recs))
                return;
            Recs.Sort((A, B) => String.CompareOrdinal(A.Name, B.Name));
            foreach (var Rec in Recs)
            {
                if (!Inodes.TryGetValue(Rec.Inum, out Hammer2Inode Child))
                {
                    MarkIncomplete();
                    continue;
                }
                string Path = Dir.Path.Length == 0 ? Rec.Name : Dir.Path + "/" + Rec.Name;
                if (NodeByPath.ContainsKey(Path))
                {
                    MarkIncomplete();
                    continue;
                }
                var Node = new RNode
                {
                    Name = Rec.Name,
                    Path = Path,
                    Inum = Rec.Inum,
                    Inode = Child,
                    IsDir = Child.IsDirectory,
                    Parent = Dir
                };
                uint Refs = RefCounts.TryGetValue(Rec.Inum, out int Cnt) ? (uint)Math.Max(1, Cnt) : 1u;
                uint NLinks = (uint)Math.Min(Child.NLinks, UInt32.MaxValue);
                Node.LinkCount = Node.IsDir ? 1u : Math.Max(1u, Refs > 1 ? Refs : NLinks);
                Dir.Children.Add(Node);
                NodeByPath[Path] = Node;
                if (Node.IsDir)
                {
                    if (!VisitedDirs.Add(Rec.Inum))
                    {
                        MarkIncomplete();
                        continue;
                    }
                    BuildDirectory(Node, Depth + 1);
                }
            }
        }

        private FilesystemItemType MapNodeType(Hammer2Inode Inode)
        {
            switch (Inode.Type)
            {
                case Hammer2Format.ObjDirectory: return FilesystemItemType.Directory;
                case Hammer2Format.ObjRegFile: return FilesystemItemType.File;
                case Hammer2Format.ObjSoftLink: return FilesystemItemType.SymLink;
                case Hammer2Format.ObjCharDev: return FilesystemItemType.Character;
                case Hammer2Format.ObjBlockDev: return FilesystemItemType.Block;
                case Hammer2Format.ObjFifo: return FilesystemItemType.Fifo;
                case Hammer2Format.ObjSocket: return FilesystemItemType.Socket;
                default:
                    MarkIncomplete();
                    return FilesystemItemType.Unknown;
            }
        }

        private FilesystemEntry MakeEntry(RNode Node)
        {
            Hammer2Inode I = Node.Inode;
            FilesystemItemType Type = MapNodeType(I);
            uint Size = 0;
            if (Type == FilesystemItemType.File || Type == FilesystemItemType.SymLink)
                Size = (uint)Math.Min(I.Size, UInt32.MaxValue);
            var E = new FilesystemEntry(Type, Node.Path, I.User, I.Group, I.Mode & 0xFFF, Size)
            {
                InodeId = Node.Inum,
                LinkCount = Node.LinkCount,
                Created = Hammer2Format.FromHammerTime(I.BTime),
                Modified = Hammer2Format.FromHammerTime(I.MTime)
            };
            if (E.Created == DateTime.MinValue)
                E.Created = Hammer2Format.FromHammerTime(I.CTime);
            if (E.Modified == DateTime.MinValue)
                E.Modified = E.Created;
            return E;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            RNode Node = FindNode(Path);
            if (Node == null || !Node.IsDir)
                return Array.Empty<FilesystemEntry>();
            var Res = new List<FilesystemEntry>(Node.Children.Count);
            foreach (var C in Node.Children)
            {
                var Type = MapNodeType(C.Inode);
                if (Type == FilesystemItemType.Unknown)
                    continue;
                Res.Add(MakeEntry(C));
            }
            return Res.ToArray();
        }

        private RNode FindNode(string Path)
        {
            if (String.IsNullOrEmpty(Path))
                return null;
            string Norm = NormalizePath(Path);
            NodeByPath.TryGetValue(Norm, out RNode Node);
            return Node;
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
            if (Parts.Count == 0)
                return "";
            return String.Join("/", Parts);
        }

        private byte[] ReadContent(RNode Node)
        {
            if (ContentCache.TryGetValue(Node.Inum, out byte[] Cached))
                return Cached;
            byte[] Data = ReadInodeData(Node.Inode);
            ContentCache[Node.Inum] = Data;
            return Data;
        }

        private byte[] ReadInodeData(Hammer2Inode Inode)
        {
            if (Inode.Size == 0)
                return Array.Empty<byte>();
            if (Inode.Size > Int32.MaxValue)
            {
                MarkIncomplete();
                return null;
            }
            int Size = (int)Inode.Size;
            var Result = new byte[Size];
            if (Inode.IsDirectData)
            {
                int Copy = Math.Min(Size, 512);
                Buffer.BlockCopy(Inode.Data, 0, Result, 0, Copy);
                if (Size > 512)
                    MarkIncomplete();
                return Result;
            }

            WalkBlockset(Inode.Data, 0, Ref =>
            {
                if (Ref.Type != Hammer2Format.BrefTypeData)
                    return;
                long Logical = (long)Ref.Key;
                if ((Logical < 0) || (Logical >= Size))
                    return;
                int ChunkBits = Ref.KeyBits == 0 ? 16 : Ref.KeyBits;
                if (ChunkBits > 20)
                {
                    MarkIncomplete();
                    return;
                }
                int LogicalSize = 1 << ChunkBits;
                int Remaining = Size - (int)Logical;
                int Take = Math.Min(LogicalSize, Remaining);
                if (Take <= 0)
                    return;
                if (Ref.DataOff == 0)
                    return;
                int Phys = Ref.PhysicalSize;
                if ((Phys <= 0) || (Phys > 4 * 1024 * 1024))
                {
                    MarkIncomplete();
                    return;
                }
                if (!TryReadRaw(Ref.PhysicalOffset, Phys, out byte[] Stored))
                {
                    MarkIncomplete();
                    return;
                }
                if (!Hammer2Format.VerifyCheck(Ref, Stored, 0, Phys))
                    MarkIncomplete();

                byte Comp = Hammer2Format.DecComp(Ref.Methods);
                if (Comp == Hammer2Format.CompNone)
                {
                    int Copy = Math.Min(Take, Stored.Length);
                    Buffer.BlockCopy(Stored, 0, Result, (int)Logical, Copy);
                    return;
                }
                var OutBuf = new byte[Math.Max(LogicalSize, Take)];
                if (!Hammer2Format.DecompressData(Comp, Stored, OutBuf, out int OutLen))
                {
                    MarkIncomplete();
                    return;
                }
                int CopyLen = Math.Min(Take, OutLen);
                Buffer.BlockCopy(OutBuf, 0, Result, (int)Logical, CopyLen);
            });
            return Result;
        }

        public byte[] Read(string Path)
        {
            RNode Node = FindNode(Path);
            if (Node == null || Node.IsDir)
                return null;
            if (MapNodeType(Node.Inode) != FilesystemItemType.File)
                return null;
            return ReadContent(Node);
        }

        public string ReadLink(string Path)
        {
            RNode Node = FindNode(Path);
            if (Node == null || MapNodeType(Node.Inode) != FilesystemItemType.SymLink)
                return null;
            byte[] Data = ReadContent(Node);
            return Data == null ? null : Encoding.UTF8.GetString(Data);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            RNode Node = FindNode(Path);
            if (Node == null)
                return null;
            var Type = MapNodeType(Node.Inode);
            if ((Type != FilesystemItemType.Character) && (Type != FilesystemItemType.Block))
                return null;
            return new DeviceInfo(Node.Inode.RMajor, Node.Inode.RMinor);
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = RootInode.User;
            Group = RootInode.Group;
            Mode = RootInode.Mode & 0xFFF;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            RNode Node = FindNode(Path);
            if (Node == null || !Node.IsDir)
                return null;
            return "hammer2:" + Node.Inum.ToString();
        }
    }
}
