using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for RSX-11M Files-11 ODS-1 volumes. The home block is at LBN 1,
    /// the index file bitmap at HM2$L_IBMAPLBN and file headers are at
    /// IBMAPLBN + IBMAPSize + fileNum - 1. Directory files contain 16-byte
    /// RADIX-50 entries; data uses 4-byte (count,LBN) retrieval pointers.
    /// </summary>
    public sealed class Ods1Reader : IFilesystemReader, IReadCompleteness,
        IRootFsInfo, IDirectoryIdentity
    {
        private const int MaxDepth = 64;

        private sealed class Node
        {
            public string Name = "";
            public string Path = "";
            public bool IsDir;
            public ushort FileNum;
            public Ods1FileHeader Header;
            public readonly List<Node> Children = new List<Node>();
            public FilesystemItemType Type =>
                IsDir ? FilesystemItemType.Directory : FilesystemItemType.File;
        }

        private readonly byte[] Data;
        private readonly int TotalBlocks;
        private readonly Ods1Home Home;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes =
            new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<ushort> SeenDirs = new HashSet<ushort>();
        private bool Complete = true;

        public Ods1Reader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if ((Data.Length < 4 * 512) || ((Data.Length % 512) != 0))
                throw new InvalidOperationException("Not an ODS-1 volume");
            TotalBlocks = Data.Length / 512;
            if (!TryReadBlock(1, out byte[] HomeBlock) ||
                !Ods1Home.TryParse(HomeBlock, out Home) ||
                (Home.Iblb == 0) || (Home.Ibsz == 0) ||
                (Home.Iblb + Home.Ibsz + 4 > (uint)TotalBlocks))
                throw new InvalidOperationException("ODS-1 home block not found");
            if (!TryGetHeader(4, out Ods1FileHeader RootHeader) ||
                (RootHeader.Seq != 4))
                throw new InvalidOperationException("Invalid ODS-1 MFD header");
            Root = new Node
            {
                Name = "/", Path = "", IsDir = true,
                FileNum = RootHeader.FileNum, Header = RootHeader
            };
            Nodes[""] = Root;
            SeenDirs.Add(Root.FileNum);
            LoadDirectory(Root, 0);
        }

        public static bool IsOds1(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 4 * 512) ||
                ((Data.Length % 512) != 0))
                return false;
            byte[] HomeBlock = new byte[512];
            Array.Copy(Data, 512, HomeBlock, 0, 512);
            if (!Ods1Home.TryParse(HomeBlock, out Ods1Home H))
                return false;
            long HeaderLbn = (long)H.Iblb + H.Ibsz + 4 - 1;
            int Total = Data.Length / 512;
            if ((HeaderLbn < 0) || (HeaderLbn >= Total))
                return false;
            byte[] Header = new byte[512];
            Array.Copy(Data, HeaderLbn * 512, Header, 0, 512);
            if (!Ods1FileHeader.TryParse(Header, out Ods1FileHeader F))
                return false;
            return (F.FileNum == 4) && (F.Seq == 4);
        }

        public string VolumeName => Home.VolumeName;
        public long VolumeBytes => Data.LongLength;
        public int BlockSizeBytes => 512;
        public long TotalBlocksValue => TotalBlocks;
        public int TotalBlocksCount => TotalBlocks;
        public ushort MaxFiles => Home.Fmax;
        public uint IndexBitmapLbn => Home.Iblb;
        public ushort IndexBitmapBlocks => Home.Ibsz;
        public ushort StructureLevel => Home.Vlev;
        public ushort ClusterFactor => Home.Sbcl;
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
                ushort Uic = C.Header.OwnerUic;
                Result.Add(new FilesystemEntry(C.Type, C.Path,
                    (uint)((Uic >> 8) & 0xFF), (uint)(Uic & 0xFF),
                    Ods1Format.DecodeProtection(C.Header.Protection, C.IsDir), Size)
                {
                    Created = C.Header.Created,
                    Modified = C.Header.Modified,
                    InodeId = C.FileNum,
                    LinkCount = 1
                });
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            ushort Uic = Root.Header.OwnerUic;
            User = (uint)((Uic >> 8) & 0xFF);
            Group = (uint)(Uic & 0xFF);
            Mode = Ods1Format.DecodeProtection(Root.Header.Protection, true);
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || !N.IsDir)
                return null;
            return "ods1:" + N.FileNum;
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
            var Latest = new Dictionary<string, Ods1DirEntry>(
                StringComparer.OrdinalIgnoreCase);
            var Order = new List<string>();
            for (int Off = 0; Off + 16 <= Raw.Length; Off += 16)
            {
                if (!Ods1DirEntry.TryParse(Raw, Off, out Ods1DirEntry E))
                    continue;
                if ((E.FileNum == 0) || (E.FileNum > Home.Fmax))
                    continue; // empty slot / RSX-11M uninitialised UFD pattern
                if (String.IsNullOrEmpty(E.Name))
                    continue;
                string Key = E.Name + "." + E.Type;
                if (!Latest.TryGetValue(Key, out Ods1DirEntry Existing))
                {
                    Latest[Key] = E;
                    Order.Add(Key);
                }
                else if (E.Version > Existing.Version)
                {
                    Latest[Key] = E;
                }
            }
            Order.Sort(StringComparer.OrdinalIgnoreCase);
            var UsedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string Key in Order)
            {
                Ods1DirEntry E = Latest[Key];
                if (Dir == Root && (E.FileNum <= Ods1Format.ReservedFiles))
                    continue;
                if (Dir == Root && (E.FileNum == 4))
                    continue;
                if (!TryGetFullHeader(E.FileNum, out Ods1FileHeader Header))
                {
                    Complete = false;
                    continue;
                }
                if (Header.Seq != E.Seq)
                {
                    Complete = false;
                    continue;
                }
                bool IsDir = E.IsDirectory;
                string Name = IsDir ? E.Name : E.FullName;
                if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == "..") ||
                    (Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0) ||
                    !UsedNames.Add(Name))
                {
                    Complete = false;
                    continue;
                }
                string ChildPath = (Dir.Path.Length == 0) ?
                    Name : Dir.Path + "/" + Name;
                var Child = new Node
                {
                    Name = Name, Path = ChildPath, IsDir = IsDir,
                    FileNum = Header.FileNum, Header = Header
                };
                Dir.Children.Add(Child);
                Nodes[ChildPath] = Child;
                if (IsDir)
                {
                    if (!SeenDirs.Add(Header.FileNum))
                    {
                        Complete = false;
                        continue;
                    }
                    LoadDirectory(Child, Depth + 1);
                }
            }
        }

        private long HeaderLbn(int FileNum) =>
            (long)Home.Iblb + Home.Ibsz + FileNum - 1;

        private bool TryGetHeader(int FileNum, out Ods1FileHeader Header)
        {
            Header = null;
            if ((FileNum < 1) || (FileNum == 0))
                return false;
            long Lbn = HeaderLbn(FileNum);
            if (!TryReadBlock(Lbn, out byte[] Block))
                return false;
            if (!Ods1FileHeader.TryParse(Block, out Ods1FileHeader H))
                return false;
            if (H.FileNum != FileNum)
                return false;
            Header = H;
            return true;
        }

        private bool TryGetFullHeader(int FileNum, out Ods1FileHeader Header)
        {
            if (!TryGetHeader(FileNum, out Header))
                return false;
            var Seen = new HashSet<int> { FileNum };
            int Guard = 0;
            while (Header.ExtFileNum != 0)
            {
                if (++Guard > 64)
                    return false;
                int ExtNum = Header.ExtFileNum;
                if (!Seen.Add(ExtNum))
                    return false;
                long Lbn = HeaderLbn(ExtNum);
                if (!TryReadBlock(Lbn, out byte[] Block) ||
                    !Ods1FileHeader.TryParse(Block, out Ods1FileHeader Ext))
                    return false;
                if (Ext.FileNum != ExtNum)
                    return false;
                Header.Extents.AddRange(Ext.Extents);
                Header.ExtFileNum = Ext.ExtFileNum;
                Header.ExtFileSeq = Ext.ExtFileSeq;
            }
            return true;
        }

        private bool TryReadFileData(Ods1FileHeader Header, int Size,
            out byte[] Content)
        {
            Content = null;
            int Blocks = (Size + 511) / 512;
            byte[] Result = new byte[Size];
            for (int I = 0; I < Blocks; I++)
            {
                if (!TryReadMappedBlock(Header, (uint)I + 1u, out byte[] Block))
                    return false;
                int Count = Math.Min(512, Size - I * 512);
                Array.Copy(Block, 0, Result, I * 512, Count);
            }
            Content = Result;
            return true;
        }

        private bool TryReadMappedBlock(Ods1FileHeader Header, uint Vbn,
            out byte[] Block)
        {
            Block = null;
            uint Start = 1;
            foreach (Ods1Extent E in Header.Extents)
            {
                if ((Vbn >= Start) && (Vbn < Start + E.BlockCount))
                {
                    uint Lbn = E.StartLbn + (Vbn - Start);
                    if (E.StartLbn == 0)
                    {
                        Block = new byte[512];
                        return true;
                    }
                    return TryReadBlock((long)Lbn, out Block);
                }
                Start += E.BlockCount;
            }
            return false;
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
