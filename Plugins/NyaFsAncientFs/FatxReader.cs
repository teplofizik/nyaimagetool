using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for Xbox FATX filesystems. The superblock is 4 KiB ("FATX"),
    /// followed by a FAT16/FAT32 table at 4 KiB and clusters. Directory
    /// entries are 64 bytes with UTF-8 names up to 42 bytes and FATX
    /// timestamps (epoch 2000, 2-second resolution).
    /// </summary>
    public sealed class FatxReader : IFilesystemReader, IReadCompleteness,
        IRootFsInfo, IDirectoryIdentity
    {
        private const int MaxDepth = 64;

        private sealed class Node
        {
            public string Name = "";
            public string Path = "";
            public bool IsDir;
            public uint Cluster;
            public uint Size;
            public byte Attributes;
            public DateTime Created;
            public DateTime Modified;
            public readonly List<Node> Children = new List<Node>();
            public FilesystemItemType Type =>
                IsDir ? FilesystemItemType.Directory : FilesystemItemType.File;
        }

        private readonly byte[] Data;
        private readonly FatxSuperblock Super;
        private readonly FatxLayout Layout;
        private readonly int SectorSize;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes =
            new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<uint> SeenDirs = new HashSet<uint>();
        private bool Complete = true;

        public FatxReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryIdentify(Data, out Super, out Layout, out SectorSize))
                throw new InvalidOperationException("Not a FATX volume");
            Root = new Node
            {
                Name = "/", Path = "", IsDir = true,
                Cluster = Super.RootCluster,
                Attributes = FatxFormat.AttrDirectory
            };
            Nodes[""] = Root;
            SeenDirs.Add(Root.Cluster);
            LoadDirectory(Root, 0);
        }

        private static bool TryValidateCandidate(byte[] Data,
            FatxSuperblock Super, int SectorSize, out FatxLayout Layout,
            out int RootEntries)
        {
            Layout = null;
            RootEntries = 0;
            if (!FatxLayout.TryCompute(Data.LongLength, SectorSize,
                    (int)Super.SectorsPerCluster, out Layout))
                return false;
            long Media = Layout.ReadFat(Data, 0);
            if ((Media & 0xFFFF) != 0xFFF8)
                return false;
            if ((Super.RootCluster < 1) ||
                (Super.RootCluster > Layout.MaxCluster))
                return false;
            long RootOff = Layout.OffsetOfCluster(Super.RootCluster);
            if ((RootOff < 0) ||
                (RootOff + Layout.ClusterBytes > Data.Length))
                return false;
            uint RootFat = Layout.ReadFat(Data, Super.RootCluster);
            if (!(Layout.IsEndEntry(RootFat) ||
                  (Layout.IsDataEntry(RootFat) &&
                   (RootFat <= Layout.MaxCluster))))
                return false;
            // Count valid-looking entries in the first root cluster to score
            // the 512/4096 sector-size candidates.
            int Entries = Layout.ClusterBytes / FatxFormat.DirEntrySize;
            int Count = 0;
            for (int I = 0; I < Entries; I++)
            {
                int Off = (int)RootOff + I * FatxFormat.DirEntrySize;
                if (!FatxDirEntry.TryParse(Data, Off, out FatxDirEntry E))
                    return false;
                if (E.IsEnd)
                    break;
                if (E.IsDeleted || E.NameLength > FatxFormat.MaxNameBytes)
                    continue;
                if (FatxFormat.TryDecodeName(E.NameBytes, E.NameLength, out _))
                    Count++;
            }
            RootEntries = Count;
            return true;
        }

        private static bool TryIdentify(byte[] Data, out FatxSuperblock Super,
            out FatxLayout Layout, out int SectorSize)
        {
            Super = null;
            Layout = null;
            SectorSize = 512;
            if ((Data == null) || (Data.Length < 8192) ||
                !FatxSuperblock.TryParse(Data, out FatxSuperblock S))
                return false;
            FatxLayout Best = null;
            int BestSector = 0;
            int BestScore = -1;
            foreach (int Candidate in new[] { 512, 4096 })
            {
                if ((Data.Length % Candidate) != 0)
                    continue;
                if (TryValidateCandidate(Data, S, Candidate,
                        out FatxLayout L, out int Score))
                {
                    if (Score > BestScore)
                    {
                        Best = L; BestSector = Candidate; BestScore = Score;
                    }
                }
            }
            if (Best == null)
                return false;
            Super = S; Layout = Best; SectorSize = BestSector;
            return true;
        }

        public static bool IsFatx(byte[] Data) =>
            TryIdentify(Data, out _, out _, out _);

        public string VolumeName => "FATX";
        public uint VolumeId => Super.VolumeId;
        public long VolumeBytes => Data.LongLength;
        public int BlockSizeBytes => SectorSize;
        public long TotalBlocksValue => Data.LongLength / SectorSize;
        public int TotalBlocksCount =>
            (int)Math.Min(Int32.MaxValue, Data.LongLength / SectorSize);
        public uint SectorsPerCluster => Super.SectorsPerCluster;
        public int ClusterBytes => Layout.ClusterBytes;
        public uint RootCluster => Super.RootCluster;
        public bool IsFat16 => Layout.IsFat16;
        public long FatSize => Layout.FatSize;
        public bool IsComplete => Complete;

        public byte[] Read(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || N.IsDir)
                return null;
            if (N.Size == 0)
                return Array.Empty<byte>();
            if (N.Size > Int32.MaxValue)
            {
                Complete = false;
                return null;
            }
            if (!TryReadFileData(N, (int)N.Size, out byte[] Bytes))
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
                bool Ro = (C.Attributes & FatxFormat.AttrReadOnly) != 0;
                uint Mode = C.IsDir ? (Ro ? 0x16Du : 0x1EDu) :
                    (Ro ? 0x124u : 0x1A4u);
                Result.Add(new FilesystemEntry(C.Type, C.Path, 0, 0, Mode,
                    C.IsDir ? 0u : C.Size)
                {
                    Created = C.Created,
                    Modified = C.Modified,
                    InodeId = C.Cluster,
                    LinkCount = 1
                });
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group,
            out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0x1EDu;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node N = Find(Path);
            if ((N == null) || !N.IsDir)
                return null;
            return "fatx:" + N.Cluster;
        }

        private void LoadDirectory(Node Dir, int Depth)
        {
            if (Depth > MaxDepth)
            {
                Complete = false;
                return;
            }
            uint Cluster = Dir.Cluster;
            var Chain = new HashSet<uint>();
            var Children = new List<Node>();
            var Names = new HashSet<string>(StringComparer.Ordinal);
            int EntriesPerCluster = Layout.ClusterBytes / FatxFormat.DirEntrySize;
            while (true)
            {
                if ((Cluster < 1) || (Cluster > Layout.MaxCluster) ||
                    !Chain.Add(Cluster))
                {
                    Complete = false;
                    break;
                }
                long BaseOff = Layout.OffsetOfCluster(Cluster);
                if ((BaseOff < 0) || (BaseOff + Layout.ClusterBytes > Data.Length))
                {
                    Complete = false;
                    break;
                }
                bool EndOfDir = false;
                for (int I = 0; I < EntriesPerCluster; I++)
                {
                    int Off = (int)BaseOff + I * FatxFormat.DirEntrySize;
                    if (!FatxDirEntry.TryParse(Data, Off, out FatxDirEntry E))
                    {
                        Complete = false;
                        EndOfDir = true;
                        break;
                    }
                    if (E.IsEnd)
                    {
                        EndOfDir = true;
                        break;
                    }
                    if (E.IsDeleted)
                        continue;
                    if ((E.NameLength < 1) ||
                        (E.NameLength > FatxFormat.MaxNameBytes) ||
                        !FatxFormat.TryDecodeName(E.NameBytes, E.NameLength,
                            out string Name))
                    {
                        Complete = false;
                        continue;
                    }
                    if (E.IsVolume)
                        continue;
                    bool IsDir = E.IsDirectory;
                    if (!Names.Add(Name))
                    {
                        Complete = false;
                        continue;
                    }
                    if (IsDir && ((E.FirstCluster < 1) ||
                        (E.FirstCluster > Layout.MaxCluster)))
                    {
                        Complete = false;
                        continue;
                    }
                    uint FileSize = IsDir ? 0u : E.FileSize;
                    if (!IsDir && (FileSize > 0) &&
                        ((E.FirstCluster < 1) ||
                         (E.FirstCluster > Layout.MaxCluster)))
                    {
                        Complete = false;
                        continue;
                    }
                    string ChildPath = (Dir.Path.Length == 0) ?
                        Name : Dir.Path + "/" + Name;
                    var Child = new Node
                    {
                        Name = Name, Path = ChildPath, IsDir = IsDir,
                        Cluster = E.FirstCluster, Size = FileSize,
                        Attributes = E.Attributes,
                        Created = FatxFormat.UnpackDateTime(
                            E.CreatedDate, E.CreatedTime),
                        Modified = FatxFormat.UnpackDateTime(
                            E.ModifiedDate, E.ModifiedTime)
                    };
                    Children.Add(Child);
                }
                if (EndOfDir)
                    break;
                uint Next = Layout.ReadFat(Data, Cluster);
                if (Layout.IsEndEntry(Next))
                    break;
                if (Layout.IsDataEntry(Next) &&
                    (Next <= Layout.MaxCluster))
                {
                    Cluster = Next;
                    continue;
                }
                Complete = false;
                break;
            }
            foreach (Node Child in Children)
            {
                Dir.Children.Add(Child);
                Nodes[Child.Path] = Child;
                if (Child.IsDir)
                {
                    if (!SeenDirs.Add(Child.Cluster))
                    {
                        Complete = false;
                        continue;
                    }
                    LoadDirectory(Child, Depth + 1);
                }
            }
        }

        private bool TryReadFileData(Node N, int Size, out byte[] Content)
        {
            Content = null;
            if (N.Cluster < 1)
                return false;
            byte[] Result = new byte[Size];
            var Visited = new HashSet<uint>();
            uint Cluster = N.Cluster;
            int Off = 0;
            while (Off < Size)
            {
                if ((Cluster < 1) || (Cluster > Layout.MaxCluster) ||
                    !Visited.Add(Cluster))
                    return false;
                long BaseOff = Layout.OffsetOfCluster(Cluster);
                if ((BaseOff < 0) || (BaseOff + Layout.ClusterBytes > Data.Length))
                    return false;
                int Take = Math.Min(Layout.ClusterBytes, Size - Off);
                Array.Copy(Data, BaseOff, Result, Off, Take);
                Off += Take;
                if (Off >= Size)
                    break;
                uint Next = Layout.ReadFat(Data, Cluster);
                if (!Layout.IsDataEntry(Next) ||
                    (Next > Layout.MaxCluster))
                    return false;
                Cluster = Next;
            }
            Content = Result;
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
