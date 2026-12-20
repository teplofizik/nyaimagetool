using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using FFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsBfs
{
    /// <summary>
    /// Haiku package (.hpkg, format 2.1) writer. Builds a valid package with the
    /// heap compressed as none/zlib/zstd chunks, a package attributes section and
    /// a TOC attribute tree. Only regular files, directories and symlinks are
    /// supported (HPKG has no device/FIFO/socket nodes).
    /// </summary>
    public sealed class HpkgWriter : Writer
    {
        private enum WKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class WNode
        {
            public string Name;
            public string Path;
            public WKind Kind;
            public uint Permissions;
            public DateTime Created;
            public DateTime Modified;
            public byte[] Content;
            public string LinkTarget;
            public readonly List<WNode> Children = new List<WNode>();
            public readonly Dictionary<string, byte[]> Xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            public HpkgFormat.RawRef DataRef;
            public readonly Dictionary<string, HpkgFormat.RawRef> XattrRefs = new Dictionary<string, HpkgFormat.RawRef>(StringComparer.Ordinal);
        }

        private readonly string PkgName;
        private readonly string PkgSummary;
        private readonly string PkgDescription;
        private readonly string PkgVendor;
        private readonly string PkgPackager;
        private readonly string PkgLicense;
        private readonly string PkgInstallPath;
        private readonly string PkgArch;
        private readonly string Compression;
        private readonly string Major;
        private readonly string Minor;
        private readonly string Micro;
        private readonly string PreRelease;
        private readonly uint Revision;

        private byte[] FsData;

        public HpkgWriter(string Name = "nyafs", string Version = "1.0.0", uint Revision = 1,
            string Architecture = "x86_64", string Summary = "", string Description = "",
            string Vendor = "NyaImageTool", string Packager = "NyaImageTool",
            string License = "", string InstallPath = "", string Compression = "zlib")
        {
            PkgName = String.IsNullOrEmpty(Name) ? "nyafs" : Name;
            PkgSummary = Summary ?? "";
            PkgDescription = Description ?? "";
            PkgVendor = String.IsNullOrEmpty(Vendor) ? "NyaImageTool" : Vendor;
            PkgPackager = String.IsNullOrEmpty(Packager) ? "NyaImageTool" : Packager;
            PkgLicense = License ?? "";
            PkgInstallPath = InstallPath ?? "";
            PkgArch = String.IsNullOrEmpty(Architecture) ? "x86_64" : Architecture;
            this.Compression = String.IsNullOrEmpty(Compression) ? "zlib" : Compression.ToLowerInvariant();
            this.Revision = Revision;

            string Core = String.IsNullOrEmpty(Version) ? "1.0.0" : Version;
            int Dash = Core.IndexOf('-');
            if (Dash >= 0)
            {
                PreRelease = Core.Substring(Dash + 1);
                Core = Core.Substring(0, Dash);
            }
            else
                PreRelease = "";
            var Parts = Core.Split('.');
            if ((Parts.Length < 1) || (Parts.Length > 3))
                throw new ArgumentException("HPKG version must be major[.minor[.micro]][-prerelease]", nameof(Version));
            Major = String.IsNullOrEmpty(Parts[0]) ? "0" : Parts[0];
            Minor = (Parts.Length > 1 && Parts[1].Length > 0) ? Parts[1] : "0";
            Micro = (Parts.Length > 2 && Parts[2].Length > 0) ? Parts[2] : "0";
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        private static string ShortName(string Filename)
        {
            if (String.IsNullOrEmpty(Filename))
                return "";
            int Pos = Filename.LastIndexOf('/');
            return (Pos >= 0) ? Filename.Substring(Pos + 1) : Filename;
        }

        private static void ValidateName(string Name, string What)
        {
            if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == "..") ||
                (Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0))
                throw new InvalidOperationException("HPKG: invalid " + What + " name '" + Name + "'");
            int Length = Encoding.UTF8.GetByteCount(Name);
            if ((Length == 0) || (Length > 255))
                throw new InvalidOperationException("HPKG: " + What + " name is too long: '" + Name + "'");
        }

        private static WNode Collect(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                throw new InvalidOperationException("HPKG: root directory is missing");
            var Root = new WNode
            {
                Name = "",
                Path = "",
                Kind = WKind.Directory,
                Permissions = Fs.Fs.Root.Mode & 0xFFF
            };
            CollectChildren(Fs.Fs.Root, Root);
            SortChildren(Root);
            return Root;
        }

        private static void SortChildren(WNode Node)
        {
            Node.Children.Sort((A, B) => String.CompareOrdinal(A.Name, B.Name));
            foreach (var Child in Node.Children)
                SortChildren(Child);
        }

        private static void CollectChildren(Dir Dir, WNode Parent)
        {
            var Seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Dir.Items)
            {
                string Name = ShortName(Item.Filename);
                ValidateName(Name, "entry");
                if (!Seen.Add(Name))
                    throw new InvalidOperationException("HPKG: duplicate entry '" + Name + "'");

                var Node = new WNode
                {
                    Name = Name,
                    Path = (Parent.Path.Length == 0) ? Name : Parent.Path + "/" + Name,
                    Permissions = Item.Mode & 0xFFF,
                    Created = Item.Created,
                    Modified = Item.Modified
                };
                if (Item.Xattrs != null)
                {
                    foreach (var X in Item.Xattrs)
                    {
                        ValidateName(X.Key, "attribute");
                        if (X.Value == null)
                            continue;
                        Node.Xattrs[X.Key] = X.Value;
                    }
                }

                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Node.Kind = WKind.Directory;
                        Parent.Children.Add(Node);
                        CollectChildren((Dir)Item, Node);
                        continue;
                    case FilesystemItemType.File:
                        Node.Kind = WKind.File;
                        Node.Content = ((FFile)Item).Content ?? Array.Empty<byte>();
                        break;
                    case FilesystemItemType.SymLink:
                        Node.Kind = WKind.SymLink;
                        Node.LinkTarget = ((SymLink)Item).Target ?? "";
                        break;
                    default:
                        throw new InvalidOperationException("HPKG: unsupported item type " + Item.ItemType);
                }
                Parent.Children.Add(Node);
            }
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            try
            {
                if (String.IsNullOrEmpty(PkgName) || (PkgName.IndexOf('\0') >= 0) ||
                    (PkgName.IndexOf('/') >= 0))
                    return false;
                if ((PkgArchCode(PkgArch) < 0) || (CompressionCode(Compression) < 0))
                    return false;
                if ((Major.IndexOf('\0') >= 0) || (Minor.IndexOf('\0') >= 0) ||
                    (Micro.IndexOf('\0') >= 0) || (PreRelease.IndexOf('\0') >= 0))
                    return false;
                Collect(Fs);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryBuild(Fs))
                throw new InvalidOperationException("HPKG writer cannot build the package (only files, directories and symlinks with valid names/attributes are supported)");
        }

        private bool TryBuild(LinuxFilesystem Fs)
        {
            try
            {
                if (!CheckFilesystem(Fs))
                    return false;
                var Root = Collect(Fs);
                var DataHeap = new MemoryStream();
                AllocateData(Root, DataHeap);

                var TOCRoot = new List<HpkgFormat.AttrNode>();
                foreach (var Child in Root.Children)
                    TOCRoot.Add(BuildEntryAttr(Child, 0));

                byte[] TOCSection = HpkgFormat.BuildAttributeSection(TOCRoot,
                    out uint TOCStringsLength, out uint TOCStringsCount);

                var AttrRoot = BuildPackageAttributes();
                byte[] AttrSection = HpkgFormat.BuildAttributeSection(AttrRoot,
                    out uint AttrStringsLength, out uint AttrStringsCount);

                byte[] DataBytes = DataHeap.ToArray();
                long HeapLength = (long)DataBytes.Length + TOCSection.Length + AttrSection.Length;
                if (HeapLength > int.MaxValue)
                    return false;
                byte[] Uncompressed = new byte[(int)HeapLength];
                Buffer.BlockCopy(DataBytes, 0, Uncompressed, 0, DataBytes.Length);
                Buffer.BlockCopy(TOCSection, 0, Uncompressed, DataBytes.Length, TOCSection.Length);
                Buffer.BlockCopy(AttrSection, 0, Uncompressed, DataBytes.Length + TOCSection.Length, AttrSection.Length);

                int CompressionId = CompressionCode(Compression);
                byte[] Compressed = CompressHeap(Uncompressed, CompressionId, out int ChunkTableEntries);
                long CompressedSize = Compressed.Length;
                long TotalSize = HpkgFormat.HeaderSize + CompressedSize;
                if (TotalSize > int.MaxValue)
                    return false;

                var Result = new byte[(int)TotalSize];
                var Header = Result.AsSpan(0, HpkgFormat.HeaderSize);
                HpkgFormat.Magic.CopyTo(Header);
                BinaryPrimitives.WriteUInt16BigEndian(Header.Slice(4), HpkgFormat.HeaderSize);
                BinaryPrimitives.WriteUInt16BigEndian(Header.Slice(6), HpkgFormat.FormatVersion);
                BinaryPrimitives.WriteUInt64BigEndian(Header.Slice(8), (ulong)TotalSize);
                BinaryPrimitives.WriteUInt16BigEndian(Header.Slice(16), HpkgFormat.FormatMinorVersion);
                BinaryPrimitives.WriteUInt16BigEndian(Header.Slice(18), (ushort)CompressionId);
                BinaryPrimitives.WriteUInt32BigEndian(Header.Slice(20), HpkgFormat.ChunkSize);
                BinaryPrimitives.WriteUInt64BigEndian(Header.Slice(24), (ulong)CompressedSize);
                BinaryPrimitives.WriteUInt64BigEndian(Header.Slice(32), (ulong)Uncompressed.Length);
                BinaryPrimitives.WriteUInt32BigEndian(Header.Slice(40), (uint)AttrSection.Length);
                BinaryPrimitives.WriteUInt32BigEndian(Header.Slice(44), AttrStringsLength);
                BinaryPrimitives.WriteUInt32BigEndian(Header.Slice(48), AttrStringsCount);
                BinaryPrimitives.WriteUInt32BigEndian(Header.Slice(52), 0);
                BinaryPrimitives.WriteUInt64BigEndian(Header.Slice(56), (ulong)TOCSection.Length);
                BinaryPrimitives.WriteUInt64BigEndian(Header.Slice(64), TOCStringsLength);
                BinaryPrimitives.WriteUInt64BigEndian(Header.Slice(72), TOCStringsCount);
                Buffer.BlockCopy(Compressed, 0, Result, HpkgFormat.HeaderSize, Compressed.Length);
                FsData = Result;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void AllocateData(WNode Node, MemoryStream DataHeap)
        {
            if (Node.Kind == WKind.File)
            {
                if (Node.Content.Length > 0)
                    Node.DataRef = StoreRaw(Node.Content, DataHeap);
            }
            foreach (var Pair in Node.Xattrs)
                Node.XattrRefs[Pair.Key] = StoreRaw(Pair.Value, DataHeap);
            foreach (var Child in Node.Children)
                AllocateData(Child, DataHeap);
        }

        private static HpkgFormat.RawRef StoreRaw(byte[] Value, MemoryStream Heap)
        {
            if (Value.Length <= HpkgFormat.MaxInlineData)
                return HpkgFormat.RawRef.FromInline(Value);
            ulong Offset = (ulong)Heap.Position;
            Heap.Write(Value, 0, Value.Length);
            return HpkgFormat.RawRef.FromHeap(Offset, (ulong)Value.Length);
        }

        private HpkgFormat.AttrNode BuildEntryAttr(WNode Node, int Depth)
        {
            if (Depth > 64)
                throw new InvalidOperationException("HPKG: directory tree too deep");
            var Attrs = new List<HpkgFormat.AttrNode>();
            uint DefaultPerm;
            switch (Node.Kind)
            {
                case WKind.Directory:
                    DefaultPerm = 0x1ED;
                    Attrs.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFileType, HpkgFormat.FileTypeDirectory));
                    break;
                case WKind.SymLink:
                    DefaultPerm = 0x1FF;
                    Attrs.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFileType, HpkgFormat.FileTypeSymlink));
                    break;
                default:
                    DefaultPerm = 0x1A4;
                    break;
            }
            if (Node.Permissions != DefaultPerm)
                Attrs.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFilePermissions, Node.Permissions));

            var MT = TimeParts(Node.Modified);
            var CT = TimeParts(Node.Created);
            Attrs.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFileATime, MT.Seconds));
            Attrs.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFileMTime, MT.Seconds));
            Attrs.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFileCrTime, CT.Seconds));
            if (MT.Nanos != 0)
            {
                Attrs.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFileATimeNanos, MT.Nanos));
                Attrs.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFileMTimeNanos, MT.Nanos));
            }
            if (CT.Nanos != 0)
                Attrs.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFileCrTimeNanos, CT.Nanos));

            if (Node.Kind == WKind.SymLink)
                Attrs.Add(HpkgFormat.MakeString(HpkgFormat.AttrSymlinkPath, Node.LinkTarget ?? ""));
            else if ((Node.Kind == WKind.File) && (Node.DataRef != null))
                Attrs.Add(HpkgFormat.MakeRaw(HpkgFormat.AttrData, Node.DataRef));

            foreach (var Pair in Node.XattrRefs)
            {
                var XAttr = HpkgFormat.MakeString(HpkgFormat.AttrFileAttribute, Pair.Key);
                XAttr.Children.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrFileAttributeType,
                    XattrTypeCode(Pair.Key)));
                XAttr.Children.Add(HpkgFormat.MakeRaw(HpkgFormat.AttrData, Pair.Value));
                Attrs.Add(XAttr);
            }

            foreach (var Child in Node.Children)
                Attrs.Add(BuildEntryAttr(Child, Depth + 1));

            var Entry = HpkgFormat.MakeString(HpkgFormat.AttrDirectoryEntry, Node.Name);
            Entry.Children = Attrs;
            return Entry;
        }

        private static (uint Seconds, uint Nanos) TimeParts(DateTime Time)
        {
            if (Time == DateTime.MinValue)
                return (0, 0);
            var Utc = (Time.Kind == DateTimeKind.Utc)
                ? Time
                : ((Time.Kind == DateTimeKind.Unspecified) ? DateTime.SpecifyKind(Time, DateTimeKind.Utc)
                                                            : Time.ToUniversalTime());
            var Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            double TotalSeconds = (Utc - Epoch).TotalSeconds;
            if (TotalSeconds <= 0)
                return (0, 0);
            ulong Seconds = (ulong)Math.Floor(TotalSeconds);
            if (Seconds > uint.MaxValue)
                Seconds = uint.MaxValue;
            long RemainingTicks = Utc.Ticks % TimeSpan.TicksPerSecond;
            uint Nanos = (uint)(RemainingTicks * 100);
            return ((uint)Seconds, Nanos);
        }

        private HpkgFormat.AttrNode BuildVersionNode()
        {
            var MajorNode = HpkgFormat.MakeString(HpkgFormat.AttrPackageVersionMajor, Major);
            if (!String.IsNullOrEmpty(Minor))
                MajorNode.Children.Add(HpkgFormat.MakeString(HpkgFormat.AttrPackageVersionMinor, Minor));
            if (!String.IsNullOrEmpty(Micro))
                MajorNode.Children.Add(HpkgFormat.MakeString(HpkgFormat.AttrPackageVersionMicro, Micro));
            if (!String.IsNullOrEmpty(PreRelease))
                MajorNode.Children.Add(HpkgFormat.MakeString(HpkgFormat.AttrPackageVersionPreRelease, PreRelease));
            if (Revision != 0)
                MajorNode.Children.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrPackageVersionRevision, Revision));
            return MajorNode;
        }

        private List<HpkgFormat.AttrNode> BuildPackageAttributes()
        {
            var Root = new List<HpkgFormat.AttrNode>
            {
                HpkgFormat.MakeString(HpkgFormat.AttrPackageName, PkgName),
                HpkgFormat.MakeString(HpkgFormat.AttrPackageSummary,
                    String.IsNullOrEmpty(PkgSummary) ? PkgName : PkgSummary)
            };
            if (!String.IsNullOrEmpty(PkgDescription))
                Root.Add(HpkgFormat.MakeString(HpkgFormat.AttrPackageDescription, PkgDescription));
            Root.Add(HpkgFormat.MakeString(HpkgFormat.AttrPackageVendor, PkgVendor));
            Root.Add(HpkgFormat.MakeString(HpkgFormat.AttrPackagePackager, PkgPackager));
            Root.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrPackageFlags, 0));
            Root.Add(HpkgFormat.MakeUInt(HpkgFormat.AttrPackageArchitecture, (ulong)PkgArchCode(PkgArch)));
            Root.Add(BuildVersionNode());
            if (!String.IsNullOrEmpty(PkgLicense))
                Root.Add(HpkgFormat.MakeString(HpkgFormat.AttrPackageLicense, PkgLicense));
            if (!String.IsNullOrEmpty(PkgInstallPath))
                Root.Add(HpkgFormat.MakeString(HpkgFormat.AttrPackageInstallPath, PkgInstallPath));
            var Provides = HpkgFormat.MakeString(HpkgFormat.AttrPackageProvides, PkgName);
            Provides.Children.Add(BuildVersionNode());
            Root.Add(Provides);
            return Root;
        }

        private static int PkgArchCode(string Arch)
        {
            switch ((Arch ?? "").ToLowerInvariant())
            {
                case "any": return 0;
                case "x86": return 1;
                case "x86_gcc2": return 2;
                case "source": return 3;
                case "x86_64": return 4;
                case "ppc": return 5;
                case "arm": return 6;
                case "m68k": return 7;
                case "sparc": return 8;
                case "arm64": case "aarch64": return 9;
                case "riscv64": return 10;
                default: return -1;
            }
        }

        private static int CompressionCode(string Compression)
        {
            switch ((Compression ?? "").ToLowerInvariant())
            {
                case "none": case "store": case "0": return HpkgFormat.CompressionNone;
                case "zlib": case "gzip": case "deflate": return HpkgFormat.CompressionZlib;
                case "zstd": return HpkgFormat.CompressionZstd;
                default: return -1;
            }
        }

        private static uint XattrTypeCode(string Name)
        {
            switch (Name)
            {
                case "BEOS:TYPE": return 0x4D494D53;       // MIMS
                case "BEOS:APP_SIG": return 0x4D494D53;
                case "BEOS:APP_FLAGS": return 0x41505046;  // APPF
                case "BEOS:FILE_TYPES": return 0x4D534747; // MSGG
                case "BEOS:ICON": return 0x5649434E;       // VICN
                case "META:TYPE": return 0x43535452;       // CSTR
                case "META:S:DESC": return 0x4D534443;     // MSDC
                case "META:PREF_APP": return 0x4D534947;   // MSIG
                case "META:PPATH": return 0x4D505448;      // MPTH
                case "META:FILE_TYPES": return 0x4D534747;
                case "META:ICON": return 0x4D49434E;       // MICN
                case "META:L:STD_ICON": return 0x49434F4E; // ICON
                default: return 0x43535452;                // CSTR
            }
        }

        private static byte[] CompressHeap(byte[] Raw, int Compression, out int ChunkTableEntries)
        {
            ChunkTableEntries = 0;
            if (Compression == HpkgFormat.CompressionNone)
                return Raw;

            int ChunkCount = (Raw.Length + HpkgFormat.ChunkSize - 1) / HpkgFormat.ChunkSize;
            var Body = new MemoryStream();
            var Table = new List<ushort>();

            for (int Index = 0; Index < ChunkCount; Index++)
            {
                int Offset = Index * HpkgFormat.ChunkSize;
                int Length = Math.Min(HpkgFormat.ChunkSize, Raw.Length - Offset);
                var Chunk = new byte[Length];
                Buffer.BlockCopy(Raw, Offset, Chunk, 0, Length);
                byte[] Compressed;
                if (Compression == HpkgFormat.CompressionZlib)
                {
                    using (var Output = new MemoryStream())
                    using (var Zlib = new ZLibStream(Output, CompressionLevel.Optimal, true))
                    {
                        Zlib.Write(Chunk, 0, Chunk.Length);
                        Zlib.Dispose();
                        Compressed = Output.ToArray();
                    }
                }
                else
                {
                    using (var Compressor = new ZstdSharp.Compressor())
                        Compressed = Compressor.Wrap(Chunk).ToArray();
                }

                byte[] Stored = (Compressed.Length < Chunk.Length) ? Compressed : Chunk;
                if (Stored.Length > ushort.MaxValue + 1)
                    throw new InvalidOperationException("HPKG: compressed chunk too large");
                Body.Write(Stored, 0, Stored.Length);
                if (Index < ChunkCount - 1)
                    Table.Add((ushort)(Stored.Length - 1));
            }

            ChunkTableEntries = Table.Count;
            var Result = new byte[Body.Length + Table.Count * 2];
            byte[] BodyBytes = Body.ToArray();
            Buffer.BlockCopy(BodyBytes, 0, Result, 0, BodyBytes.Length);
            int TableOffset = BodyBytes.Length;
            foreach (ushort Entry in Table)
            {
                BinaryPrimitives.WriteUInt16BigEndian(Result.AsSpan(TableOffset, 2), Entry);
                TableOffset += 2;
            }
            return Result;
        }
    }
}
