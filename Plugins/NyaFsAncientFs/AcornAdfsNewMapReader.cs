using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Reader for RISC OS ADFS FileCore new-map ("E+"/big map) volumes with
    /// long-filename big directories. Boot block at 0xC00, zoned allocation
    /// map with zone/cross checks, indirect disc addresses and "SBPr"/"oven"
    /// big directories.
    /// </summary>
    public sealed class AcornAdfsNewMapReader : IFilesystemReader, IRootFsInfo,
        IDirectoryIdentity, IReadCompleteness
    {
        private sealed class Node
        {
            public string Name = "";
            public string Path = "";
            public bool IsDir;
            public uint Load;
            public uint Exec;
            public uint Length;
            public uint IndDiscAddr;
            public byte Attributes;
            public uint Mode;
            public Dictionary<string, byte[]> Xattrs;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly AdfsNewMapRecord Record;
        private readonly AdfsNewMapGeometry Geom;
        private readonly AdfsNewMapMapData Map;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes =
            new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly HashSet<uint> SeenDirs = new HashSet<uint>();
        private bool Complete = true;

        public AcornAdfsNewMapReader(byte[] Data, string SourceName = null)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!TryOpenMetadata(Data, out Record, out Geom, out Map))
                throw new InvalidOperationException("Not an Acorn ADFS new-map image");
            if ((ulong)Data.Length < Record.DiscSize)
                throw new InvalidOperationException("Acorn ADFS new-map image is truncated");
            Root = new Node
            {
                Name = "$", Path = "", IsDir = true, Length = Record.RootSize,
                IndDiscAddr = Record.Root, Attributes = 0x0B, Mode = 0x1ED,
                Xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            };
            Nodes[""] = Root;
            SeenDirs.Add(Root.IndDiscAddr);
            try
            {
                LoadDirectory(Root, Record.RootSize, 0, true);
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch
            {
                throw new InvalidOperationException("Acorn ADFS new-map directory tree is malformed");
            }
        }

        private static bool TryOpenMetadata(byte[] Data, out AdfsNewMapRecord R,
            out AdfsNewMapGeometry G, out AdfsNewMapMapData M)
        {
            R = null;
            G = null;
            M = null;
            if ((Data == null) ||
                (Data.Length < AcornAdfsNewMapFormat.BootBlockOffset +
                    AcornAdfsNewMapFormat.BootBlockSize))
                return false;
            if (AcornAdfsNewMapFormat.BootChecksum(Data,
                    AcornAdfsNewMapFormat.BootBlockOffset,
                    AcornAdfsNewMapFormat.BootBlockSize) !=
                Data[AcornAdfsNewMapFormat.BootBlockOffset +
                    AcornAdfsNewMapFormat.BootBlockSize - 1])
                return false;
            if (!AdfsNewMapRecord.TryParse(Data,
                    AcornAdfsNewMapFormat.BootBlockOffset +
                    AcornAdfsNewMapFormat.DiscRecordOffset, out R))
                return false;
            if (!AdfsNewMapGeometry.TryCreate(R, out G, out _))
                return false;
            if ((ulong)Data.Length < R.DiscSize)
                return false;
            if (!AdfsNewMapMapData.TryParse(Data, G, out M, out _))
                return false;
            return true;
        }

        public static bool IsAcornAdfsNewMap(byte[] Data, string SourceName = null)
        {
            if (!TryOpenMetadata(Data, out AdfsNewMapRecord R,
                    out AdfsNewMapGeometry G, out AdfsNewMapMapData M))
                return false;
            if (!M.TryReadObject(R.Root, (int)R.RootSize, out byte[] RootData,
                    out _))
                return false;
            return AdfsNewMapBigDir.TryParse(RootData, out AdfsNewMapBigDir Dir,
                out _) && (Dir.Name == "$") && (Dir.ParentId == R.Root);
        }

        public long VolumeBytes => Data.Length;
        public string Title => Record.DiscName;
        public int DiscId => Record.DiscId;
        public int BootOption => Record.BootOption;
        public int TotalSectorsCount =>
            (int)Math.Min(Int32.MaxValue, Record.DiscSize / (ulong)Record.SecSize);
        public int SectorSize => Record.SecSize;
        public int MapZones => Record.NZones;
        public long FreeBytes => Map.FreeBytes;
        public bool IsComplete => Complete;

        private void LoadDirectory(Node Dir, uint Length, int Depth, bool IsRoot)
        {
            if (Depth > AcornAdfsNewMapFormat.MaxDepth)
                throw new InvalidOperationException("ADFS directory tree too deep");
            if ((Length < AcornAdfsNewMapFormat.BigDirMinSize) ||
                ((Length % AcornAdfsNewMapFormat.BigDirMinSize) != 0) ||
                (Length > AcornAdfsNewMapFormat.BigDirMaxSize))
                throw new InvalidOperationException("ADFS invalid directory length");
            if (!Map.TryReadObject(Dir.IndDiscAddr, (int)Length, out byte[] Raw,
                    out string Error))
                throw new InvalidOperationException("ADFS directory data: " + Error);
            if (!AdfsNewMapBigDir.TryParse(Raw, out AdfsNewMapBigDir Big,
                    out Error))
                throw new InvalidOperationException("ADFS big directory: " + Error);
            if (IsRoot)
            {
                if ((Big.Name != "$") || (Big.ParentId != Dir.IndDiscAddr))
                    throw new InvalidOperationException("ADFS wrong root directory header");
            }
            else if (Big.Name != Dir.Name)
            {
                throw new InvalidOperationException("ADFS directory name mismatch");
            }
            foreach (AdfsNewMapBigDirEntry E in Big.Entries)
            {
                string ChildPath = (Dir.Path.Length == 0) ? E.Name :
                    Dir.Path + "/" + E.Name;
                if (Nodes.ContainsKey(ChildPath))
                    throw new InvalidOperationException("ADFS duplicate path");
                var Child = new Node
                {
                    Name = E.Name, Path = ChildPath, IsDir = E.IsDirectory,
                    Load = E.Load, Exec = E.Exec, Length = E.Length,
                    IndDiscAddr = E.IndDiscAddr, Attributes = E.Attributes,
                    Mode = E.IsDirectory ? 0x1EDu :
                        AcornAdfsNewMapFormat.FileMode(E.Attributes),
                    Xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal)
                    {
                        ["adfs.load"] = BitConverterLE(E.Load),
                        ["adfs.exec"] = BitConverterLE(E.Exec),
                        ["adfs.access"] = new[] { E.Attributes }
                    }
                };
                Dir.Children.Add(Child);
                Nodes[ChildPath] = Child;
                if (E.IsDirectory)
                {
                    if ((E.Length < AcornAdfsNewMapFormat.BigDirMinSize) ||
                        ((E.Length % AcornAdfsNewMapFormat.BigDirMinSize) != 0) ||
                        (E.IndDiscAddr == 0))
                        throw new InvalidOperationException("ADFS invalid child directory");
                    if (!SeenDirs.Add(E.IndDiscAddr))
                        throw new InvalidOperationException("ADFS directory cycle");
                    if (!Map.TryReadObject(E.IndDiscAddr, (int)E.Length,
                            out byte[] ChildRaw, out Error))
                        throw new InvalidOperationException("ADFS child directory: " + Error);
                    if (!AdfsNewMapBigDir.TryParse(ChildRaw,
                            out AdfsNewMapBigDir ChildBig, out Error))
                        throw new InvalidOperationException("ADFS child directory: " + Error);
                    if ((ChildBig.Name != E.Name) ||
                        (ChildBig.ParentId != Dir.IndDiscAddr))
                        throw new InvalidOperationException("ADFS child directory header mismatch");
                    CallChildParsed(Child, ChildBig, Depth + 1);
                }
            }
        }

        private void CallChildParsed(Node Child, AdfsNewMapBigDir ChildBig,
            int Depth) => LoadDirectoryFromParsed(Child, ChildBig, Depth);

        private void LoadDirectoryFromParsed(Node Dir, AdfsNewMapBigDir Big,
            int Depth)
        {
            if (Depth > AcornAdfsNewMapFormat.MaxDepth)
                throw new InvalidOperationException("ADFS directory tree too deep");
            foreach (AdfsNewMapBigDirEntry E in Big.Entries)
            {
                string ChildPath = (Dir.Path.Length == 0) ? E.Name :
                    Dir.Path + "/" + E.Name;
                if (Nodes.ContainsKey(ChildPath))
                    throw new InvalidOperationException("ADFS duplicate path");
                var Child = new Node
                {
                    Name = E.Name, Path = ChildPath, IsDir = E.IsDirectory,
                    Load = E.Load, Exec = E.Exec, Length = E.Length,
                    IndDiscAddr = E.IndDiscAddr, Attributes = E.Attributes,
                    Mode = E.IsDirectory ? 0x1EDu :
                        AcornAdfsNewMapFormat.FileMode(E.Attributes),
                    Xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal)
                    {
                        ["adfs.load"] = BitConverterLE(E.Load),
                        ["adfs.exec"] = BitConverterLE(E.Exec),
                        ["adfs.access"] = new[] { E.Attributes }
                    }
                };
                Dir.Children.Add(Child);
                Nodes[ChildPath] = Child;
                if (E.IsDirectory)
                {
                    if ((E.Length < AcornAdfsNewMapFormat.BigDirMinSize) ||
                        ((E.Length % AcornAdfsNewMapFormat.BigDirMinSize) != 0) ||
                        (E.IndDiscAddr == 0))
                        throw new InvalidOperationException("ADFS invalid child directory");
                    if (!SeenDirs.Add(E.IndDiscAddr))
                        throw new InvalidOperationException("ADFS directory cycle");
                    if (!Map.TryReadObject(E.IndDiscAddr, (int)E.Length,
                            out byte[] ChildRaw, out string Error))
                        throw new InvalidOperationException("ADFS child directory: " + Error);
                    if (!AdfsNewMapBigDir.TryParse(ChildRaw,
                            out AdfsNewMapBigDir ChildBig, out Error))
                        throw new InvalidOperationException("ADFS child directory: " + Error);
                    if ((ChildBig.Name != E.Name) ||
                        (ChildBig.ParentId != Dir.IndDiscAddr))
                        throw new InvalidOperationException("ADFS child directory header mismatch");
                    LoadDirectoryFromParsed(Child, ChildBig, Depth + 1);
                }
            }
        }

        private static byte[] BitConverterLE(uint Value) => new[]
        {
            (byte)Value, (byte)(Value >> 8), (byte)(Value >> 16),
            (byte)(Value >> 24)
        };

        private Node Resolve(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/"))
                return Root;
            string Norm = Path.Replace('\\', '/').Trim('/');
            var Parts = new List<string>();
            foreach (string P in Norm.Split('/'))
            {
                if ((P.Length == 0) || (P == "."))
                    continue;
                if (P == "..")
                    return null;
                Parts.Add(P);
            }
            if (Parts.Count == 0)
                return Root;
            return Nodes.TryGetValue(String.Join("/", Parts), out Node N) ? N : null;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || !Dir.IsDir)
                return Array.Empty<FilesystemEntry>();
            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (Node C in Dir.Children)
            {
                var E = new FilesystemEntry(
                    C.IsDir ? FilesystemItemType.Directory : FilesystemItemType.File,
                    C.Path, 0, 0, C.Mode, C.IsDir ? 0u : C.Length)
                {
                    Xattrs = C.Xattrs,
                    InodeId = C.IndDiscAddr >> 8,
                    LinkCount = 1
                };
                Result.Add(E);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node N = Resolve(Path);
            if ((N == null) || N.IsDir)
                return null;
            if (!Map.TryReadObject(N.IndDiscAddr, (int)N.Length,
                    out byte[] Bytes, out _))
            {
                Complete = false;
                return null;
            }
            return Bytes;
        }

        public string ReadLink(string Path) => null;
        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0x1ED;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Node N = Resolve(Path);
            if ((N == null) || !N.IsDir)
                return null;
            return "adfs:" + N.Path;
        }
    }
}
