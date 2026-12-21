using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for OpenVMS Files-11 ODS-2 volumes. Uses the home block and the
    /// INDEXF.SYS file (file 1,1) to locate 512-byte file headers, follows
    /// retrieval pointers (formats 0-3) and parses packed variable-length
    /// directory records starting from the MFD (file 4,4).
    /// </summary>
    public sealed class Ods2Reader : IFilesystemReader, IReadCompleteness,
        IRootFsInfo, IDirectoryIdentity
    {
        private const int MaxDepth = 64;

        private sealed class Node
        {
            public string Name = "";
            public string Path = "";
            public bool IsDir;
            public uint FileNumber;
            public Ods2FileHeader Header;
            public readonly List<Node> Children = new List<Node>();
            public FilesystemItemType Type =>
                IsDir ? FilesystemItemType.Directory : FilesystemItemType.File;
        }

        private readonly byte[] Data;
        private readonly int TotalBlocks;
        private readonly Ods2Home Home;
        private readonly Ods2FileHeader IndexHeader;
        private readonly Dictionary<string, Node> Nodes =
            new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<uint> SeenDirs = new HashSet<uint>();
        private readonly Node Root;
        private bool Complete = true;

        public Ods2Reader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if ((Data.Length < 3 * 512) || ((Data.Length % 512) != 0))
                throw new InvalidOperationException("Not an ODS-2 volume");
            TotalBlocks = Data.Length / 512;
            if (!TryFindHome(out Home))
                throw new InvalidOperationException("ODS-2 home block not found");
            long IdxLbn = (long)Home.IbmapLbn + Home.IbmapSize;
            if (!TryReadBlock(IdxLbn, out byte[] IdxBlock) ||
                !Ods2FileHeader.TryParse(IdxBlock, out IndexHeader) ||
                (IndexHeader.Fid.Num != 1) || (IndexHeader.Fid.Seq != 1) ||
                (IndexHeader.Fid.Nmx != 0))
                throw new InvalidOperationException("Invalid ODS-2 index file header");
            if (IndexHeader.IsDirectory || (IndexHeader.Extents.Count == 0))
                throw new InvalidOperationException("Invalid ODS-2 index file map");

            var RootFid = new Ods2Fid { Num = 4, Seq = 4, Rvn = 0, Nmx = 0 };
            if (!TryGetHeader(RootFid, out Ods2FileHeader RootHeader) ||
                !RootHeader.IsDirectory)
                throw new InvalidOperationException("Invalid ODS-2 root directory");
            Root = new Node
            {
                Name = "/", Path = "", IsDir = true,
                FileNumber = RootHeader.Fid.FileNumber, Header = RootHeader
            };
            SeenDirs.Add(Root.FileNumber);
            Nodes[""] = Root;
            LoadDirectory(Root, 0);
        }

        private bool TryFindHome(out Ods2Home Found)
        {
            Found = null;
            int MaxLbn = Math.Min(99, TotalBlocks - 1);
            for (int Lbn = 1; Lbn <= MaxLbn; Lbn++)
            {
                if (!TryReadBlock(Lbn, out byte[] Block))
                    continue;
                if (!Ods2Home.TryParse(Block, out Ods2Home H))
                    continue;
                if (H.HomeLbn != (uint)Lbn)
                    continue;
                Found = H;
                return true;
            }
            return false;
        }

        public static bool IsOds2(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 3 * 512) ||
                ((Data.Length % 512) != 0))
                return false;
            int Total = Data.Length / 512;
            for (int Lbn = 1; Lbn <= Math.Min(99, Total - 1); Lbn++)
            {
                byte[] Block = new byte[512];
                Array.Copy(Data, (long)Lbn * 512, Block, 0, 512);
                if (!Ods2Home.TryParse(Block, out Ods2Home H) ||
                    (H.HomeLbn != (uint)Lbn))
                    continue;
                long Idx = (long)H.IbmapLbn + H.IbmapSize;
                if ((Idx <= 0) || (Idx >= Total))
                    return false;
                byte[] IdxBlock = new byte[512];
                Array.Copy(Data, Idx * 512, IdxBlock, 0, 512);
                if (!Ods2FileHeader.TryParse(IdxBlock, out Ods2FileHeader IH))
                    return false;
                return (IH.Fid.Num == 1) && (IH.Fid.Seq == 1) &&
                    (IH.Fid.Nmx == 0);
            }
            return false;
        }

        public string VolumeName => Home.VolumeName;
        public long VolumeBytes => Data.LongLength;
        public int BlockSizeBytes => 512;
        public long TotalBlocksValue => TotalBlocks;
        public int TotalBlocksCount => TotalBlocks;
        public uint MaxFiles => Home.MaxFiles;
        public ushort ReservedFiles => Home.ResFiles;
        public ushort StructureLevel => Home.StructureLevel;
        public uint HomeBlockLbn => Home.HomeLbn;
        public uint IndexBitmapLbn => Home.IbmapLbn;
        public ushort IndexBitmapBlocks => Home.IbmapSize;
        public ushort ClusterFactor => Home.Cluster;
        public bool IsComplete => Complete;

        public byte[] Read(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || N.IsDir)
                return null;
            long Size = N.Header.FileSize;
            if ((Size < 0) || (Size > Int32.MaxValue))
            {
                Complete = false;
                return null;
            }
            if (Size == 0)
                return Array.Empty<byte>();
            if (!TryReadFileData(N.Header, (int)Size, out byte[] Bytes))
            {
                Complete = false;
                return null;
            }
            return Bytes;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || !N.IsDir)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(N.Children.Count);
            foreach (Node C in N.Children)
            {
                uint Size = C.IsDir ? 0u :
                    (uint)Math.Min(Math.Max(C.Header.FileSize, 0), UInt32.MaxValue);
                Result.Add(new FilesystemEntry(C.Type, C.Path,
                    C.Header.OwnerMember, C.Header.OwnerGroup,
                    Ods2Format.DecodeProtection(C.Header.FileProt), Size)
                {
                    Created = Ods2Format.FromVmsTime(C.Header.CreateDate),
                    Modified = Ods2Format.FromVmsTime(C.Header.RevDate),
                    InodeId = C.FileNumber,
                    LinkCount = 1
                });
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.Header.OwnerMember;
            Group = Root.Header.OwnerGroup;
            Mode = Ods2Format.DecodeProtection(Root.Header.FileProt);
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || !N.IsDir)
                return null;
            return "ods2:" + N.FileNumber;
        }

        private void LoadDirectory(Node Dir, int Depth)
        {
            if (Depth > MaxDepth)
            {
                Complete = false;
                return;
            }
            long Size = Dir.Header.FileSize;
            if ((Size <= 0) || (Size > Int32.MaxValue))
            {
                if (Size < 0) Complete = false;
                return;
            }
            if (!TryReadFileData(Dir.Header, (int)Size, out byte[] Raw))
            {
                Complete = false;
                return;
            }
            var Latest = new Dictionary<string, Ods2DirEntry>(StringComparer.OrdinalIgnoreCase);
            var Order = new List<string>();
            int Blocks = Raw.Length / 512;
            for (int B = 0; B < Blocks; B++)
            {
                byte[] Block = new byte[512];
                Array.Copy(Raw, B * 512, Block, 0, 512);
                int Off = 0;
                while (Off + 2 <= 512)
                {
                    ushort RecSize = Ods2Format.ReadU16(Block, Off);
                    if (RecSize == 0xFFFF)
                        break;
                    if ((RecSize < 4) || (Off + 2 + RecSize > 512))
                    {
                        Complete = false;
                        break;
                    }
                    int Flags = Block[Off + 4];
                    int NameCount = Block[Off + 5];
                    int RecEnd = Off + 2 + RecSize;
                    if ((Off + 6 + NameCount > RecEnd) || (NameCount == 0))
                    {
                        Complete = false;
                        Off = RecEnd;
                        continue;
                    }
                    int EntriesStart = Off + 6 + ((NameCount + 1) & ~1);
                    if (EntriesStart > RecEnd)
                    {
                        Complete = false;
                        Off = RecEnd;
                        continue;
                    }
                    string RecName = Encoding.ASCII.GetString(Block, Off + 6, NameCount);
                    for (int P = EntriesStart; P + 8 <= RecEnd; P += 8)
                    {
                        var Entry = new Ods2DirEntry
                        {
                            Name = RecName,
                            Version = Ods2Format.ReadU16(Block, P),
                            Fid = Ods2Fid.Read(Block, P + 2)
                        };
                        if (Entry.Fid.Num == 0)
                            continue;
                        string Key = RecName.ToUpperInvariant();
                        if (!Latest.TryGetValue(Key, out Ods2DirEntry Existing))
                        {
                            Latest[Key] = Entry;
                            Order.Add(Key);
                        }
                        else if (Entry.Version > Existing.Version)
                        {
                            Latest[Key] = Entry;
                        }
                    }
                    Off = RecEnd;
                }
            }

            Order.Sort(StringComparer.OrdinalIgnoreCase);
            var UsedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string Key in Order)
            {
                Ods2DirEntry E = Latest[Key];
                if ((Dir == Root) && (E.Fid.FileNumber <= Home.ResFiles))
                    continue; // reserved system files
                if (!TryGetFullHeader(E.Fid, out Ods2FileHeader Header))
                {
                    Complete = false;
                    continue;
                }
                if (Header.Fid.Seq != E.Fid.Seq)
                {
                    Complete = false;
                    continue;
                }
                bool IsDir = Header.IsDirectory;
                string Name = E.Name;
                if (IsDir && Name.EndsWith(".DIR", StringComparison.OrdinalIgnoreCase))
                    Name = Name.Substring(0, Name.Length - 4);
                else if (!IsDir && Name.EndsWith(".", StringComparison.Ordinal))
                    Name = Name.Substring(0, Name.Length - 1);
                if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == "..") ||
                    (Name.IndexOf('/') >= 0) || !UsedNames.Add(Name))
                {
                    Complete = false;
                    continue;
                }
                string ChildPath = (Dir.Path.Length == 0) ?
                    Name : Dir.Path + "/" + Name;
                var Child = new Node
                {
                    Name = Name,
                    Path = ChildPath,
                    IsDir = IsDir,
                    FileNumber = Header.Fid.FileNumber,
                    Header = Header
                };
                Dir.Children.Add(Child);
                Nodes[ChildPath] = Child;
                if (IsDir)
                {
                    if ((Header.Fid.FileNumber == 0) ||
                        !SeenDirs.Add(Header.Fid.FileNumber))
                    {
                        Complete = false;
                        continue;
                    }
                    LoadDirectory(Child, Depth + 1);
                }
            }
        }

        private bool TryGetHeader(Ods2Fid Wanted, out Ods2FileHeader Header)
        {
            Header = null;
            uint FileNum = Wanted.FileNumber;
            if (FileNum == 0)
                return false;
            long Vbn = (long)FileNum - 1L + Home.IbmapVbn + Home.IbmapSize;
            if (!TryReadIndexVbn((ulong)Vbn, out byte[] Block))
                return false;
            if (!Ods2FileHeader.TryParse(Block, out Ods2FileHeader H))
                return false;
            if ((H.Fid.Num != Wanted.Num) || (H.Fid.Nmx != Wanted.Nmx) ||
                (H.Fid.Seq != Wanted.Seq))
                return false;
            if ((H.Fid.Rvn != Wanted.Rvn) && (H.Fid.Rvn != 0))
                return false;
            Header = H;
            return true;
        }

        private bool TryGetFullHeader(Ods2Fid Wanted, out Ods2FileHeader Header)
        {
            if (!TryGetHeader(Wanted, out Header))
                return false;
            var Seen = new HashSet<uint> { Header.Fid.FileNumber };
            int Guard = 0;
            while ((Header.ExtFid.Num != 0) || (Header.ExtFid.Nmx != 0))
            {
                if (++Guard > 256)
                    return false;
                Ods2Fid NextFid = Header.ExtFid;
                if (!TryGetHeader(NextFid, out Ods2FileHeader Ext))
                    return false;
                if (!Seen.Add(Ext.Fid.FileNumber))
                    return false;
                Header.Extents.AddRange(Ext.Extents);
                Header.ExtFid = Ext.ExtFid;
            }
            return true;
        }

        private bool TryReadIndexVbn(ulong Vbn, out byte[] Block)
        {
            return TryReadMappedBlock(IndexHeader, Vbn, out Block);
        }

        private bool TryReadMappedBlock(Ods2FileHeader Header, ulong Vbn, out byte[] Block)
        {
            Block = null;
            if (Vbn == 0)
                return false;
            ulong Start = 1;
            foreach (Ods2Extent E in Header.Extents)
            {
                if ((Vbn >= Start) && (Vbn < Start + E.BlockCount))
                {
                    uint Lbn = E.StartLbn + (uint)(Vbn - Start);
                    if (E.StartLbn == 0xFFFFFFFFu)
                    {
                        Block = new byte[512];
                        return true;
                    }
                    return TryReadBlock(Lbn, out Block);
                }
                Start += E.BlockCount;
            }
            return false;
        }

        private bool TryReadFileData(Ods2FileHeader Header, int Size, out byte[] Content)
        {
            Content = null;
            int Blocks = (Size + 511) / 512;
            if ((ulong)Blocks > 0x7FFFFFFF)
                return false;
            byte[] Result = new byte[Size];
            for (int I = 0; I < Blocks; I++)
            {
                if (!TryReadMappedBlock(Header, (ulong)I + 1, out byte[] Block))
                    return false;
                int Count = Math.Min(512, Size - I * 512);
                Array.Copy(Block, 0, Result, I * 512, Count);
            }
            Content = Result;
            return true;
        }

        private bool TryReadBlock(long Lbn, out byte[] Block)
        {
            Block = null;
            if ((Lbn < 0) || (Lbn >= TotalBlocks))
                return false;
            Block = new byte[512];
            Array.Copy(Data, Lbn * 512, Block, 0, 512);
            return true;
        }

        private Node Find(string Path)
        {
            if (String.IsNullOrEmpty(Path))
                return Root;
            string Normalized = Path.Replace('\\', '/');
            while (Normalized.IndexOf("//", StringComparison.Ordinal) >= 0)
                Normalized = Normalized.Replace("//", "/");
            Normalized = Normalized.Trim('/');
            if ((Normalized.Length == 0) || (Normalized == "."))
                return Root;
            return Nodes.TryGetValue(Normalized, out Node N) ? N : null;
        }
    }
}
