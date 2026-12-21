using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only QNX ETFS (Embedded Transaction File System) reader.
    /// Replays page transactions with a 16-byte spare/OOB record, rebuilds
    /// the .filetable, resolves short and 32+59 byte extension names and
    /// reads file data from the live clusters.
    /// </summary>
    public sealed class QnxEtfsReader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        public const int TransactionSize = 16;
        public const int EntrySize = 64;
        public const int ShortNameMax = 32;
        public const int ExtNameMax = 59;
        public const int MaxNameBytes = ShortNameMax + ExtNameMax;
        public const int RootFid = 0;
        public const int FileTableFid = 1;
        public const int FirstUserFid = 6;

        private static readonly int[] CandidatePageSizes = { 512, 1024, 2048, 4096, 8192, 16384 };
        private static readonly Dictionary<int, string> ReservedNames = new Dictionary<int, string>
        {
            { 1, ".filetable" }, { 2, ".badblks" }, { 3, ".counts" },
            { 4, ".lost+found" }, { 5, ".reserved" }
        };

        private const ushort TypeMask = 0xF000;
        private const ushort TypeFifo = 0x1000;
        private const ushort TypeChar = 0x2000;
        private const ushort TypeDir = 0x4000;
        private const ushort TypeBlock = 0x6000;
        private const ushort TypeReg = 0x8000;
        private const ushort TypeLink = 0xA000;
        private const ushort TypeSocket = 0xC000;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink,
            Fifo,
            Socket,
            Character,
            Block
        }

        private sealed class FtEntry
        {
            public int Fid;
            public bool IsExtension;
            public bool IsValid;
            public ushort EfiD;
            public ushort PfiD;
            public uint Mode;
            public uint Uid;
            public uint Gid;
            public uint ATime;
            public uint MTime;
            public uint CTime;
            public uint Size;
            public byte[] ShortName;
            public byte[] ExtName;
        }

        private sealed class PageRef
        {
            public uint Sequence;
            public int PageIndex;
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public NodeKind Kind;
            public uint User;
            public uint Group;
            public uint Perm;
            public uint FullMode;
            public ulong Size;
            public long Fid;
            public int LinkCount;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public byte[] SymlinkBytes;
            public string SymlinkTarget;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly int PageSize;
        private readonly int PageCount;
        private readonly Dictionary<uint, Dictionary<uint, PageRef>> CurrentPages = new Dictionary<uint, Dictionary<uint, PageRef>>();
        private readonly List<FtEntry> FileTable = new List<FtEntry>();
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        private uint RootUser;
        private uint RootGroup;
        private uint RootPerm;

        public long VolumeBytes => Data.Length;
        public int FileSystemPageSize => PageSize;
        public int FileSystemPageCount => PageCount;
        public bool IsComplete { get; private set; } = true;

        public QnxEtfsReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            int PageSizeFound;
            if (!TryFindPageSize(this.Data, out PageSizeFound))
                throw new InvalidOperationException("Not a QNX ETFS image");
            PageSize = PageSizeFound;
            PageCount = this.Data.Length / (PageSize + TransactionSize);
            ScanTransactions();
            ReadFileTable();
            if ((FileTable.Count == 0) || (FileTable[0] == null) || !FileTable[0].IsValid ||
                FileTable[0].IsExtension || ((FileTable[0].Mode & TypeMask) != TypeDir))
                throw new InvalidOperationException("QNX ETFS root entry is invalid");

            RootUser = FileTable[0].Uid;
            RootGroup = FileTable[0].Gid;
            RootPerm = FileTable[0].Mode & 0xFFF;
            Root = new Node
            {
                Name = "/",
                Path = "",
                Kind = NodeKind.Directory,
                User = RootUser,
                Group = RootGroup,
                Perm = RootPerm,
                FullMode = FileTable[0].Mode,
                Size = 0,
                Fid = 0,
                LinkCount = 1,
                Created = DateTime.MinValue,
                Modified = ToDateTime(FileTable[0].MTime)
            };
            Nodes[""] = Root;
            BuildTree();
        }

        public static bool IsQnxEtfs(byte[] Data, string SourceName = null)
        {
            int P;
            if (!TryFindPageSize(Data, out P))
                return false;
            try
            {
                new QnxEtfsReader(Data, SourceName);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static uint ReadU16(byte[] B, int O) => (uint)(B[O] | (B[O + 1] << 8));

        private static uint ReadU32(byte[] B, int O) =>
            (uint)(B[O] | (B[O + 1] << 8) | (B[O + 2] << 16) | (B[O + 3] << 24));

        private static byte[] NameField(byte[] B, int O, int Length)
        {
            int Len = 0;
            while ((Len < Length) && (B[O + Len] != 0))
                Len++;
            var Result = new byte[Len];
            if (Len > 0)
                Buffer.BlockCopy(B, O, Result, 0, Len);
            return Result;
        }

        private static bool TryParseTransaction(byte[] Data, int PageIndex, int PageSize, out uint Fid, out uint Cluster, out uint Sequence)
        {
            Fid = 0;
            Cluster = 0;
            Sequence = 0;
            int Unit = PageSize + TransactionSize;
            long Off = ((long)PageIndex * Unit) + PageSize;
            if ((Off < 0) || (Off + TransactionSize > Data.Length))
                return false;
            int O = (int)Off;
            Fid = ReadU32(Data, O);
            Cluster = ReadU32(Data, O + 4);
            byte TaCode = Data[O + 10];
            Sequence = ReadU32(Data, O + 12);
            if (Fid == 0xFFFFFFFFu)
                return false;
            if ((TaCode & 0x0F) != 0 && (TaCode & 0x0F) != 1)
                return false;
            return true;
        }

        private static FtEntry ParseEntry(byte[] Raw, int Fid)
        {
            if ((Raw == null) || (Raw.Length < EntrySize))
                return null;
            int Efid = (int)ReadU16(Raw, 0);
            int Pfid = (int)ReadU16(Raw, 2);
            if (Efid == 0xFFFF)
                return null;
            var E = new FtEntry
            {
                Fid = Fid,
                EfiD = (ushort)Efid,
                PfiD = (ushort)Pfid
            };
            if (Efid == 0x8000)
            {
                E.IsExtension = true;
                E.IsValid = Raw[63] == 0;
                E.ExtName = NameField(Raw, 4, ExtNameMax);
                return E;
            }
            if (Pfid == 0xFFFF)
            {
                E.IsValid = false;
                return E;
            }
            E.IsValid = true;
            E.Mode = ReadU32(Raw, 4);
            E.Uid = ReadU32(Raw, 8);
            E.Gid = ReadU32(Raw, 12);
            E.ATime = ReadU32(Raw, 16);
            E.MTime = ReadU32(Raw, 20);
            E.CTime = ReadU32(Raw, 24);
            E.Size = ReadU32(Raw, 28);
            E.ShortName = NameField(Raw, 32, ShortNameMax);
            return E;
        }

        private static bool ReservedMatchOnePage(byte[] Data, int PageIndex, int PageSize)
        {
            int Unit = PageSize + TransactionSize;
            long Off = (long)PageIndex * Unit;
            if ((Off < 0) || (Off + PageSize > Data.Length))
                return false;
            var Page = new byte[PageSize];
            Buffer.BlockCopy(Data, (int)Off, Page, 0, PageSize);
            var Root = ParseEntry(Page, 0);
            if ((Root == null) || Root.IsExtension || !Root.IsValid || ((Root.Mode & TypeMask) != TypeDir))
                return false;
            int Hits = 0;
            foreach (var Pair in ReservedNames)
            {
                int Id = Pair.Key;
                if ((Id + 1) * EntrySize > PageSize)
                    continue;
                var E = ParseEntry(Slice(Page, Id * EntrySize, EntrySize), Id);
                if ((E == null) || E.IsExtension || !E.IsValid)
                    continue;
                string N = Encoding.UTF8.GetString(E.ShortName ?? Array.Empty<byte>());
                if (N == Pair.Value)
                    Hits++;
            }
            return Hits >= 3;
        }

        private static byte[] Slice(byte[] B, int O, int L)
        {
            var R = new byte[L];
            Buffer.BlockCopy(B, O, R, 0, L);
            return R;
        }

        private static bool TryFindPageSize(byte[] Data, out int PageSize)
        {
            PageSize = 0;
            if ((Data == null) || (Data.Length < 8 * (512 + TransactionSize)))
                return false;
            foreach (int P in CandidatePageSizes)
            {
                int Unit = P + TransactionSize;
                if ((Data.Length % Unit) != 0)
                    continue;
                int Pages = Data.Length / Unit;
                // Find the current fid=1 cluster=0 page (highest sequence, later on ties).
                uint BestSeq = 0;
                int BestPage = -1;
                for (int I = 0; I < Pages; I++)
                {
                    uint Fid, Cluster, Seq;
                    if (!TryParseTransaction(Data, I, P, out Fid, out Cluster, out Seq))
                        continue;
                    if ((Fid != FileTableFid) || (Cluster != 0))
                        continue;
                    if ((BestPage < 0) || (Seq >= BestSeq))
                    {
                        BestSeq = Seq;
                        BestPage = I;
                    }
                }
                if ((BestPage >= 0) && ReservedMatchOnePage(Data, BestPage, P))
                {
                    PageSize = P;
                    return true;
                }
            }
            return false;
        }

        private void ScanTransactions()
        {
            for (int I = 0; I < PageCount; I++)
            {
                uint Fid, Cluster, Seq;
                if (!TryParseTransaction(Data, I, PageSize, out Fid, out Cluster, out Seq))
                    continue;
                Dictionary<uint, PageRef> Clusters;
                if (!CurrentPages.TryGetValue(Fid, out Clusters))
                {
                    Clusters = new Dictionary<uint, PageRef>();
                    CurrentPages[Fid] = Clusters;
                }
                PageRef Existing;
                if (!Clusters.TryGetValue(Cluster, out Existing) || (Seq >= Existing.Sequence))
                    Clusters[Cluster] = new PageRef { Sequence = Seq, PageIndex = I };
            }
        }

        private byte[] PageData(int PageIndex)
        {
            int Unit = PageSize + TransactionSize;
            long Off = (long)PageIndex * Unit;
            if ((Off < 0) || (Off + PageSize > Data.Length))
                return null;
            var Result = new byte[PageSize];
            Buffer.BlockCopy(Data, (int)Off, Result, 0, PageSize);
            return Result;
        }

        private void ReadFileTable()
        {
            Dictionary<uint, PageRef> Clusters;
            if (!CurrentPages.TryGetValue(FileTableFid, out Clusters) || !Clusters.ContainsKey(0))
                throw new InvalidOperationException("QNX ETFS .filetable is missing");
            uint MaxCluster = 0;
            foreach (uint C in Clusters.Keys)
                if (C > MaxCluster)
                    MaxCluster = C;
            if (MaxCluster >= (uint)PageCount)
                throw new InvalidOperationException("QNX ETFS .filetable is corrupt");
            int PerPage = PageSize / EntrySize;
            for (uint Cluster = 0; Cluster <= MaxCluster; Cluster++)
            {
                var Page = new byte[PageSize];
                PageRef Ref;
                if (Clusters.TryGetValue(Cluster, out Ref))
                {
                    byte[] Loaded = PageData(Ref.PageIndex);
                    if (Loaded != null)
                        Page = Loaded;
                }
                for (int K = 0; K < PerPage; K++)
                {
                    int Fid = FileTable.Count;
                    FileTable.Add(ParseEntry(Slice(Page, K * EntrySize, EntrySize), Fid));
                }
            }
        }

        private string ResolveName(FtEntry E)
        {
            byte[] Combined = E.ShortName ?? Array.Empty<byte>();
            if (E.EfiD != 0)
            {
                if ((E.EfiD < FileTable.Count) && (FileTable[E.EfiD] != null) &&
                    FileTable[E.EfiD].IsExtension && FileTable[E.EfiD].IsValid)
                {
                    byte[] Ext = FileTable[E.EfiD].ExtName ?? Array.Empty<byte>();
                    var Name = new byte[Combined.Length + Ext.Length];
                    Buffer.BlockCopy(Combined, 0, Name, 0, Combined.Length);
                    Buffer.BlockCopy(Ext, 0, Name, Combined.Length, Ext.Length);
                    Combined = Name;
                }
                else
                    IsComplete = false;
            }
            return Encoding.UTF8.GetString(Combined);
        }

        private NodeKind? KindForMode(uint Mode)
        {
            switch (Mode & TypeMask)
            {
                case TypeDir: return NodeKind.Directory;
                case TypeReg: return NodeKind.File;
                case TypeLink: return NodeKind.SymLink;
                case TypeFifo: return NodeKind.Fifo;
                case TypeSocket: return NodeKind.Socket;
                case TypeChar: return NodeKind.Character;
                case TypeBlock: return NodeKind.Block;
                default: return null;
            }
        }

        private byte[] ReadContent(FtEntry E)
        {
            if (E.Size == 0)
                return Array.Empty<byte>();
            if (E.Size > Int32.MaxValue)
            {
                IsComplete = false;
                return null;
            }
            var Result = new byte[E.Size];
            int Needed = (int)((E.Size + (uint)PageSize - 1) / (uint)PageSize);
            Dictionary<uint, PageRef> Clusters;
            CurrentPages.TryGetValue((uint)E.Fid, out Clusters);
            int Pos = 0;
            for (int Cluster = 0; (Cluster < Needed) && (Pos < Result.Length); Cluster++)
            {
                byte[] Page = null;
                PageRef Ref;
                if ((Clusters != null) && Clusters.TryGetValue((uint)Cluster, out Ref))
                    Page = PageData(Ref.PageIndex);
                if (Page == null)
                {
                    Page = new byte[PageSize];
                    for (int I = 0; I < PageSize; I++)
                        Page[I] = 0xFF;
                }
                int Take = Math.Min(PageSize, Result.Length - Pos);
                Buffer.BlockCopy(Page, 0, Result, Pos, Take);
                Pos += Take;
            }
            if (Pos < Result.Length)
                IsComplete = false;
            return Result;
        }

        private bool IsValidDirectoryFid(int Fid)
        {
            if (Fid == 0)
                return true;
            if ((Fid < FirstUserFid) || (Fid >= FileTable.Count))
                return false;
            FtEntry E = FileTable[Fid];
            return (E != null) && E.IsValid && !E.IsExtension && ((E.Mode & TypeMask) == TypeDir);
        }

        private void BuildTree()
        {
            var ByFid = new Dictionary<int, Node>();
            var ParentOf = new Dictionary<int, int>();
            var ValidFids = new List<int>();
            for (int Fid = FirstUserFid; Fid < FileTable.Count; Fid++)
            {
                FtEntry E = FileTable[Fid];
                if ((E == null) || E.IsExtension || !E.IsValid)
                    continue;
                NodeKind? K = KindForMode(E.Mode);
                if (!K.HasValue)
                {
                    IsComplete = false;
                    continue;
                }
                string Name = ResolveName(E);
                int NameBytesLen = (E.ShortName?.Length ?? 0) + (E.EfiD != 0 ? ExtLen(E.EfiD) : 0);
                if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == "..") ||
                    (Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0) ||
                    (NameBytesLen > MaxNameBytes))
                {
                    IsComplete = false;
                    continue;
                }
                var N = new Node
                {
                    Name = Name,
                    Kind = K.Value,
                    User = E.Uid,
                    Group = E.Gid,
                    Perm = E.Mode & 0xFFF,
                    FullMode = E.Mode,
                    Size = (K.Value == NodeKind.Directory) ? 0UL : E.Size,
                    Fid = Fid,
                    LinkCount = 1,
                    Modified = ToDateTime(E.MTime)
                };
                if (K.Value == NodeKind.SymLink)
                {
                    N.SymlinkBytes = ReadContent(E);
                    if (N.SymlinkBytes == null)
                    {
                        IsComplete = false;
                        N.SymlinkBytes = Array.Empty<byte>();
                    }
                    N.SymlinkTarget = Encoding.UTF8.GetString(N.SymlinkBytes);
                }
                ByFid[Fid] = N;
                int ParentFid = E.PfiD;
                if ((ParentFid == 0) || IsValidDirectoryFid(ParentFid))
                {
                    ParentOf[Fid] = ParentFid;
                    ValidFids.Add(Fid);
                }
                else
                {
                    IsComplete = false;
                }
            }

            var ChildrenOf = new Dictionary<int, List<int>>();
            foreach (int Fid in ValidFids)
            {
                int ParentFid = ParentOf[Fid];
                List<int> List;
                if (!ChildrenOf.TryGetValue(ParentFid, out List))
                {
                    List = new List<int>();
                    ChildrenOf[ParentFid] = List;
                }
                List.Add(Fid);
            }

            Node Recovered = null;
            var Attached = new HashSet<int>();
            var Stack = new Stack<KeyValuePair<int, Node>>();
            AttachChildren(0, Root, ChildrenOf, ByFid, Attached, Stack);
            SortChildren(Root);

            // Nodes not reachable from root (or in a parent cycle) go under
            // the synthetic /recovered_files directory.
            while (Attached.Count < ValidFids.Count)
            {
                int Seed = -1;
                foreach (int Fid in ValidFids)
                    if (!Attached.Contains(Fid)) { Seed = Fid; break; }
                if (Seed < 0)
                    break;
                if (Recovered == null)
                {
                    Recovered = new Node
                    {
                        Name = "recovered_files",
                        Path = "recovered_files",
                        Kind = NodeKind.Directory,
                        User = 0,
                        Group = 0,
                        Perm = 0x1ED,
                        FullMode = TypeDir | 0x1ED,
                        Fid = -1,
                        LinkCount = 1
                    };
                    Root.Children.Add(Recovered);
                    Nodes["recovered_files"] = Recovered;
                }
                Node N = ByFid[Seed];
                if (!Attached.Add(Seed))
                    continue;
                N.Path = Recovered.Path + "/" + N.Name;
                if (Nodes.ContainsKey(N.Path))
                {
                    IsComplete = false;
                    continue;
                }
                Recovered.Children.Add(N);
                Nodes[N.Path] = N;
                if (N.Kind == NodeKind.Directory)
                {
                    var ChildStack = new Stack<KeyValuePair<int, Node>>();
                    var LocalAttached = new HashSet<int>(Attached);
                    AttachChildren(Seed, N, ChildrenOf, ByFid, Attached, ChildStack);
                    SortChildren(N);
                }
                SortChildren(Recovered);
            }
        }

        private void AttachChildren(int ParentFid, Node Parent,
            Dictionary<int, List<int>> ChildrenOf, Dictionary<int, Node> ByFid,
            HashSet<int> Attached, Stack<KeyValuePair<int, Node>> Stack)
        {
            List<int> Kids;
            if (!ChildrenOf.TryGetValue(ParentFid, out Kids))
                return;
            foreach (int Fid in Kids)
            {
                if (Attached.Contains(Fid))
                    continue;
                Node N;
                if (!ByFid.TryGetValue(Fid, out N))
                    continue;
                Attached.Add(Fid);
                N.Path = (Parent.Path.Length == 0) ? N.Name : Parent.Path + "/" + N.Name;
                if (Nodes.ContainsKey(N.Path))
                {
                    IsComplete = false;
                    continue;
                }
                Parent.Children.Add(N);
                Nodes[N.Path] = N;
                if (N.Kind == NodeKind.Directory)
                    AttachChildren(Fid, N, ChildrenOf, ByFid, Attached, Stack);
            }
        }

        private int ExtLen(int EfiD) =>
            ((EfiD > 0) && (EfiD < FileTable.Count) && (FileTable[EfiD] != null) && FileTable[EfiD].IsExtension)
                ? (FileTable[EfiD].ExtName?.Length ?? 0) : 0;

        private static void SortChildren(Node Dir)
        {
            Dir.Children.Sort((A, B) => String.CompareOrdinal(A.Name, B.Name));
            foreach (Node Child in Dir.Children)
                if (Child.Kind == NodeKind.Directory)
                    SortChildren(Child);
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
            return String.Join("/", Parts);
        }

        private Node Resolve(string Path)
        {
            string Normalized = NormalizePath(Path);
            if (Normalized == null)
                return null;
            Nodes.TryGetValue(Normalized, out Node Node);
            return Node;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (Node Child in Dir.Children)
            {
                FilesystemItemType Type;
                switch (Child.Kind)
                {
                    case NodeKind.Directory: Type = FilesystemItemType.Directory; break;
                    case NodeKind.SymLink: Type = FilesystemItemType.SymLink; break;
                    case NodeKind.Fifo: Type = FilesystemItemType.Fifo; break;
                    case NodeKind.Socket: Type = FilesystemItemType.Socket; break;
                    case NodeKind.Character: Type = FilesystemItemType.Character; break;
                    case NodeKind.Block: Type = FilesystemItemType.Block; break;
                    default: Type = FilesystemItemType.File; break;
                }
                uint Size = (Child.Kind == NodeKind.Directory) ? 0u : (uint)Math.Min(Child.Size, UInt32.MaxValue);
                var Entry = new FilesystemEntry(Type, Child.Path, Child.User, Child.Group, Child.Perm, Size)
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    InodeId = Child.Fid >= 0 ? (ulong)Child.Fid : (ulong?)null,
                    LinkCount = 1
                };
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind == NodeKind.Directory))
                return null;
            if (Node.Kind == NodeKind.SymLink)
                return Node.SymlinkBytes;
            if ((Node.Kind != NodeKind.File) || (Node.Fid < 0) || (Node.Fid >= FileTable.Count))
                return null;
            return ReadContent(FileTable[(int)Node.Fid]);
        }

        public string ReadLink(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.SymLink))
                return null;
            return Node.SymlinkTarget;
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = RootUser;
            Group = RootGroup;
            Mode = RootPerm;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.Directory))
                return null;
            return "qnxetfs:" + Node.Fid.ToString();
        }
    }
}
