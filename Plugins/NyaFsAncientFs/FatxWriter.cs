using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Builds a fresh Xbox FATX volume: 4 KiB superblock, FAT16/FAT32 table,
    /// contiguous cluster chains, 64-byte directory entries with UTF-8 names
    /// and FATX timestamps.
    /// </summary>
    public sealed class FatxWriter : Writer
    {
        private const int MaxDepth = 64;

        private sealed class WNode
        {
            public string Name = "";
            public bool IsDir;
            public byte Attributes;
            public byte[] NameBytes = Array.Empty<byte>();
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content = Array.Empty<byte>();
            public readonly List<WNode> Children = new List<WNode>();
            public uint FirstCluster;
            public uint ClusterCount;
            public byte[] DirData;
        }

        private sealed class Plan
        {
            public FatxLayout Layout;
            public FatxSuperblock Super;
            public long TotalBytes;
            public WNode Root;
            public readonly List<WNode> AllNodes = new List<WNode>();
            public uint NextCluster;
            public uint RootClusterCount;
            public int SectorsPerCluster;
        }

        private byte[] FsData;

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public override bool CheckFilesystem(LinuxFilesystem Fs) => TryPlan(Fs, out _);

        private static bool TryParseLong(string V, out long R) =>
            Int64.TryParse((V ?? "").Trim(), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out R);

        private static byte[] BuildDirData(WNode Dir, int ClusterBytes,
            int EntriesPerCluster)
        {
            int Blocks = Math.Max(1, (Dir.Children.Count + EntriesPerCluster - 1) /
                EntriesPerCluster);
            byte[] Bytes = new byte[Blocks * ClusterBytes];
            Array.Fill(Bytes, FatxFormat.EndMarker);
            for (int I = 0; I < Dir.Children.Count; I++)
            {
                WNode C = Dir.Children[I];
                var E = new FatxDirEntry
                {
                    NameLength = (byte)C.NameBytes.Length,
                    Attributes = C.Attributes,
                    FirstCluster = C.FirstCluster,
                    FileSize = C.IsDir ? 0u : (uint)C.Content.LongLength,
                    CreatedTime = FatxFormat.PackTime(C.Created),
                    CreatedDate = FatxFormat.PackDate(C.Created),
                    ModifiedTime = FatxFormat.PackTime(C.Modified),
                    ModifiedDate = FatxFormat.PackDate(C.Modified),
                    AccessedTime = FatxFormat.PackTime(C.Modified),
                    AccessedDate = FatxFormat.PackDate(C.Modified)
                };
                Array.Copy(C.NameBytes, 0, E.NameBytes, 0, C.NameBytes.Length);
                byte[] Raw = E.Build();
                Array.Copy(Raw, 0, Bytes, I * FatxFormat.DirEntrySize,
                    FatxFormat.DirEntrySize);
            }
            return Bytes;
        }

        private static bool TryBuildTreeRecursive(Dir Source, WNode Parent,
            int Depth, Plan P)
        {
            if (Depth > MaxDepth)
                return false;
            var Names = new HashSet<string>(StringComparer.Ordinal);
            var Nodes = new List<WNode>();
            foreach (var Item in Source.Items)
            {
                if (Item == null)
                    return false;
                bool IsDir = Item.ItemType == FilesystemItemType.Directory;
                if (!IsDir && (Item.ItemType != FilesystemItemType.File))
                    return false;
                string Name = Item.ShortFilename ?? "";
                if (!Names.Add(Name))
                    return false;
                byte[] NameBytes = FatxFormat.EncodeName(Name);
                if (NameBytes == null)
                    return false;
                DateTime Created = (Item.Created > DateTime.UnixEpoch) ?
                    Item.Created : Item.Modified;
                DateTime Modified = (Item.Modified == DateTime.MinValue) ?
                    Created : Item.Modified;
                bool ReadOnly = ((Item.Mode & 0x92) == 0);
                byte Attr = (byte)((IsDir ? FatxFormat.AttrDirectory : 0) |
                    (ReadOnly ? FatxFormat.AttrReadOnly : 0));
                var Node = new WNode
                {
                    Name = Name, IsDir = IsDir, Attributes = Attr,
                    NameBytes = NameBytes, Created = Created,
                    Modified = Modified
                };
                if (IsDir)
                {
                    if (!(Item is Dir D) ||
                        !TryBuildTreeRecursive(D, Node, Depth + 1, P))
                        return false;
                }
                else
                {
                    if (!(Item is File F))
                        return false;
                    Node.Content = F.Content ?? Array.Empty<byte>();
                }
                Nodes.Add(Node);
            }
            Nodes.Sort((A, B) => String.CompareOrdinal(A.Name, B.Name));
            foreach (WNode N in Nodes)
            {
                Parent.Children.Add(N);
                P.AllNodes.Add(N);
            }
            return true;
        }

        private static bool TryPlan(LinuxFilesystem Fs, out Plan P)
        {
            P = null;
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;
            if (!TryParseLong(Fs.GetFilesystemOption("fatx", "sector", "512"),
                    out long OptSector) ||
                ((OptSector != 512) && (OptSector != 4096)))
                return false;
            int SectorSize = (int)OptSector;
            if (!TryParseLong(Fs.GetFilesystemOption("fatx", "cluster", "4096"),
                    out long OptCluster) || (OptCluster <= 0) ||
                (OptCluster > 4L * 1024 * 1024) ||
                ((OptCluster % SectorSize) != 0))
                return false;
            long Spc = OptCluster / SectorSize;
            if (!FatxFormat.IsAllowedSectorsPerCluster(Spc))
                return false;
            if (!TryParseLong(Fs.GetFilesystemOption("fatx", "sectors", "0"),
                    out long OptSectors) || (OptSectors < 0) ||
                (OptSectors > Int32.MaxValue))
                return false;

            var Plan0 = new Plan
            {
                Root = new WNode { IsDir = true, Attributes = FatxFormat.AttrDirectory },
                SectorsPerCluster = (int)Spc
            };
            if (!TryBuildTreeRecursive(Fs.Fs.Root, Plan0.Root, 0, Plan0))
                return false;
            int ClusterBytes = (int)OptCluster;
            int EntriesPerCluster = ClusterBytes / FatxFormat.DirEntrySize;
            if (EntriesPerCluster < 1)
                return false;
            long Needed = Math.Max(1,
                (Plan0.Root.Children.Count + EntriesPerCluster - 1) /
                EntriesPerCluster);
            foreach (WNode N in Plan0.AllNodes)
            {
                if (N.IsDir)
                {
                    int Count = Math.Max(1,
                        (N.Children.Count + EntriesPerCluster - 1) /
                        EntriesPerCluster);
                    Needed += Count;
                }
                else
                {
                    if (N.Content.LongLength > UInt32.MaxValue)
                        return false;
                    Needed += (N.Content.Length + ClusterBytes - 1) / ClusterBytes;
                }
                if (Needed > Int32.MaxValue)
                    return false;
            }

            long? ExplicitBytes = null;
            if (Fs.FsSize > 0)
            {
                if (((Fs.FsSize % SectorSize) != 0) ||
                    (Fs.FsSize > Int32.MaxValue))
                    return false;
                long Sectors = Fs.FsSize / SectorSize;
                if ((OptSectors > 0) && (OptSectors != Sectors))
                    return false;
                ExplicitBytes = Fs.FsSize;
            }
            else if (OptSectors > 0)
            {
                long Bytes = OptSectors * (long)SectorSize;
                if (Bytes > Int32.MaxValue)
                    return false;
                ExplicitBytes = Bytes;
            }

            FatxLayout Layout = null;
            long TotalBytes = 0;
            if (ExplicitBytes.HasValue)
            {
                TotalBytes = ExplicitBytes.Value;
                if (!FatxLayout.TryCompute(TotalBytes, SectorSize,
                        (int)Spc, out Layout))
                    return false;
                if ((long)Needed > Layout.MaxCluster)
                    return false;
            }
            else
            {
                long Min = Math.Max(256L * 1024,
                    8192 + Needed * (long)ClusterBytes);
                TotalBytes = ((Min + ClusterBytes - 1) / ClusterBytes) *
                    (long)ClusterBytes;
                if (TotalBytes > Int32.MaxValue)
                    return false;
                for (int Iter = 0; Iter < 32; Iter++)
                {
                    if (TotalBytes > Int32.MaxValue)
                        return false;
                    if (!FatxLayout.TryCompute(TotalBytes, SectorSize,
                            (int)Spc, out Layout))
                    {
                        TotalBytes += ClusterBytes;
                        continue;
                    }
                    long NeedBytes = FatxFormat.FatOffset + Layout.FatSize +
                        Needed * (long)ClusterBytes;
                    if ((Needed <= Layout.MaxCluster) &&
                        (TotalBytes >= NeedBytes))
                        break;
                    TotalBytes = ((NeedBytes + 4096 + ClusterBytes - 1) /
                        ClusterBytes) * (long)ClusterBytes;
                }
                if ((Layout == null) || ((long)Needed > Layout.MaxCluster))
                    return false;
            }
            Plan0.Layout = Layout;
            Plan0.TotalBytes = TotalBytes;
            Plan0.Super = new FatxSuperblock
            {
                VolumeId = FatxFormat.DefaultVolumeId,
                SectorsPerCluster = (uint)Spc,
                RootCluster = 1,
                Unknown1 = 0
            };
            Plan0.RootClusterCount = (uint)Math.Max(1,
                (Plan0.Root.Children.Count + EntriesPerCluster - 1) /
                EntriesPerCluster);
            Plan0.Root.FirstCluster = 1;
            Plan0.Root.ClusterCount = Plan0.RootClusterCount;
            uint Next = 1 + Plan0.RootClusterCount;
            foreach (WNode N in Plan0.AllNodes)
            {
                if (N.IsDir)
                {
                    N.FirstCluster = Next;
                    N.ClusterCount = (uint)Math.Max(1,
                        (N.Children.Count + EntriesPerCluster - 1) /
                        EntriesPerCluster);
                    Next += N.ClusterCount;
                }
                else if (N.Content.Length > 0)
                {
                    N.FirstCluster = Next;
                    N.ClusterCount = (uint)((N.Content.Length + ClusterBytes - 1) /
                        ClusterBytes);
                    Next += N.ClusterCount;
                }
                else
                {
                    N.FirstCluster = 0;
                    N.ClusterCount = 0;
                }
                if (Next - 1 > Layout.MaxCluster)
                    return false;
            }
            Plan0.NextCluster = Next;
            // Directories must be serialized after every child got its cluster.
            BuildDirDataRecursive(Plan0.Root, ClusterBytes, EntriesPerCluster);
            P = Plan0;
            return true;
        }

        private static void BuildDirDataRecursive(WNode Dir, int ClusterBytes,
            int EntriesPerCluster)
        {
            Dir.DirData = BuildDirData(Dir, ClusterBytes, EntriesPerCluster);
            foreach (WNode C in Dir.Children)
                if (C.IsDir)
                    BuildDirDataRecursive(C, ClusterBytes, EntriesPerCluster);
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryPlan(Fs, out Plan P))
                throw new InvalidOperationException(
                    "FATX cannot store this filesystem (files/directories only, " +
                    "UTF-8 names <=42 bytes, valid cluster/sector options and " +
                    "enough volume space)");
            FsData = Render(P);
        }

        private static void WriteChain(byte[] Image, Plan P, uint FirstCluster,
            uint Count)
        {
            if (Count == 0)
                return;
            for (uint I = 0; I < Count; I++)
            {
                uint Cluster = FirstCluster + I;
                uint Value = (I + 1 == Count) ? P.Layout.EndMarker :
                    Cluster + 1u;
                P.Layout.WriteFat(Image, Cluster, Value);
            }
        }

        private static byte[] Render(Plan P)
        {
            byte[] Image = new byte[(int)P.TotalBytes];
            Array.Copy(P.Super.Build(), 0, Image, 0,
                FatxFormat.SuperblockSize);
            P.Layout.WriteFat(Image, 0, P.Layout.MediaMarker);
            WriteChain(Image, P, P.Root.FirstCluster, P.Root.ClusterCount);
            foreach (WNode N in P.AllNodes)
                if (N.ClusterCount > 0)
                    WriteChain(Image, P, N.FirstCluster, N.ClusterCount);
            WriteDir(Image, P, P.Root);
            foreach (WNode N in P.AllNodes)
            {
                if (N.IsDir)
                    WriteDir(Image, P, N);
                else if (N.Content.Length > 0)
                {
                    long Off = P.Layout.OffsetOfCluster(N.FirstCluster);
                    Array.Copy(N.Content, 0, Image, Off, N.Content.Length);
                }
            }
            return Image;
        }

        private static void WriteDir(byte[] Image, Plan P, WNode Dir)
        {
            if (Dir.DirData == null)
                Dir.DirData = BuildDirData(Dir, P.Layout.ClusterBytes,
                    P.Layout.ClusterBytes / FatxFormat.DirEntrySize);
            long Off = P.Layout.OffsetOfCluster(Dir.FirstCluster);
            if ((Off < 0) || (Off + Dir.DirData.Length > Image.Length))
                throw new InvalidOperationException("FATX directory data overruns image");
            Array.Copy(Dir.DirData, 0, Image, Off, Dir.DirData.Length);
        }
    }
}
