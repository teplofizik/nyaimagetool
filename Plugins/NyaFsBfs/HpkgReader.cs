using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFsBfs
{
    /// <summary>
    /// Haiku package (.hpkg, format 2.x) reader. Reads the compressed heap
    /// (none, zlib or zstd chunks), package metadata attributes and the TOC
    /// attribute tree as a read-only filesystem tree (files, directories,
    /// symlinks, permissions, timestamps and extended attributes).
    /// </summary>
    public sealed class HpkgReader : IFilesystemReader, IRootFsInfo, IRootXattrs,
        IDirectoryIdentity, IReadCompleteness
    {
        public long PackageSize { get; }
        public bool IsComplete { get; private set; } = true;

        private enum NodeKind
        {
            File,
            Directory,
            SymLink
        }

        private sealed class Node
        {
            public NodeKind Kind;
            public string Name;
            public string Path;
            public uint Permissions;
            public DateTime Created = DateTime.MinValue;
            public DateTime Modified = DateTime.MinValue;
            public HpkgFormat.RawRef Data;
            public string LinkTarget;
            public readonly List<Node> Children = new List<Node>();
            public Dictionary<string, HpkgFormat.RawRef> XattrRefs;
            public Dictionary<string, byte[]> Xattrs;
        }

        private sealed class HeapReader
        {
            private readonly byte[] Data;
            private readonly int HeaderOffset;
            private readonly int Compression;
            private readonly long CompressedSize;
            private readonly long UncompressedSize;
            private readonly int ChunkSize;
            private readonly long[] ChunkOffsets;
            private readonly int ChunkCount;
            private readonly Dictionary<int, byte[]> ChunkCache = new Dictionary<int, byte[]>();

            public HeapReader(byte[] Data, int HeaderOffset, int Compression, int ChunkSize,
                long CompressedSize, long UncompressedSize)
            {
                if (UncompressedSize < 0)
                    throw new InvalidDataException("HPKG: negative heap size");
                this.Data = Data;
                this.HeaderOffset = HeaderOffset;
                this.Compression = Compression;
                this.ChunkSize = (ChunkSize > 0) ? ChunkSize : HpkgFormat.ChunkSize;
                this.CompressedSize = CompressedSize;
                this.UncompressedSize = UncompressedSize;

                if ((HeaderOffset < 0) || (CompressedSize < 0) ||
                    (HeaderOffset + CompressedSize > Data.Length))
                    throw new InvalidDataException("HPKG: heap outside file");

                if (Compression == HpkgFormat.CompressionNone)
                {
                    if (CompressedSize != UncompressedSize)
                        throw new InvalidDataException("HPKG: uncompressed heap size mismatch");
                    return;
                }
                if ((Compression != HpkgFormat.CompressionZlib) &&
                    (Compression != HpkgFormat.CompressionZstd))
                    throw new NotSupportedException("HPKG: unsupported heap compression " + Compression);

                ChunkCount = (int)((UncompressedSize + this.ChunkSize - 1) / this.ChunkSize);
                if (ChunkCount == 0)
                {
                    if (CompressedSize != 0)
                        throw new InvalidDataException("HPKG: compressed data in empty heap");
                    ChunkOffsets = new long[1];
                    return;
                }

                long TableSize = (long)(ChunkCount - 1) * 2;
                if (CompressedSize <= TableSize)
                    throw new InvalidDataException("HPKG: compressed heap too small for chunk table");
                long BodySize = CompressedSize - TableSize;
                long TableOffset = HeaderOffset + BodySize;
                ChunkOffsets = new long[ChunkCount + 1];
                ChunkOffsets[0] = 0;
                for (int I = 0; I < ChunkCount - 1; I++)
                {
                    ushort Stored = BinaryPrimitives.ReadUInt16BigEndian(
                        Data.AsSpan((int)(TableOffset + I * 2), 2));
                    long Size = (long)Stored + 1;
                    ChunkOffsets[I + 1] = ChunkOffsets[I] + Size;
                }
                ChunkOffsets[ChunkCount] = BodySize;
                if ((ChunkOffsets[ChunkCount - 1] >= BodySize) ||
                    (BodySize - ChunkOffsets[ChunkCount - 1] > this.ChunkSize) ||
                    (BodySize - ChunkOffsets[ChunkCount - 1] >
                        UncompressedSize - (long)(ChunkCount - 1) * this.ChunkSize))
                    throw new InvalidDataException("HPKG: invalid compressed chunk table");
            }

            private byte[] GetChunk(int Index)
            {
                if (ChunkCache.TryGetValue(Index, out byte[] Cached))
                    return Cached;
                if ((Index < 0) || (Index >= ChunkCount))
                    throw new InvalidDataException("HPKG: chunk index out of range");

                long UncompressedLen = (Index == ChunkCount - 1)
                    ? UncompressedSize - (long)Index * ChunkSize
                    : ChunkSize;
                long Offset = ChunkOffsets[Index];
                long CompressedLen = ChunkOffsets[Index + 1] - Offset;
                if ((CompressedLen <= 0) || (Offset + CompressedLen > CompressedSize) ||
                    (UncompressedLen < 0) || (UncompressedLen > ChunkSize))
                    throw new InvalidDataException("HPKG: invalid compressed chunk");

                byte[] Result;
                if (CompressedLen == UncompressedLen)
                {
                    Result = new byte[(int)UncompressedLen];
                    Buffer.BlockCopy(Data, (int)(HeaderOffset + Offset), Result, 0, Result.Length);
                }
                else
                {
                    var Compressed = new byte[(int)CompressedLen];
                    Buffer.BlockCopy(Data, (int)(HeaderOffset + Offset), Compressed, 0, Compressed.Length);
                    if (Compression == HpkgFormat.CompressionZlib)
                    {
                        try
                        {
                            using (var Input = new MemoryStream(Compressed, false))
                            using (var Zlib = new ZLibStream(Input, CompressionMode.Decompress))
                            using (var Output = new MemoryStream((int)UncompressedLen))
                            {
                                Zlib.CopyTo(Output);
                                Result = Output.ToArray();
                            }
                        }
                        catch (Exception E)
                        {
                            throw new InvalidDataException("HPKG: zlib chunk decompression failed", E);
                        }
                    }
                    else
                    {
                        try
                        {
                            using (var Decompressor = new ZstdSharp.Decompressor())
                                Result = Decompressor.Unwrap(Compressed).ToArray();
                        }
                        catch (Exception E)
                        {
                            throw new InvalidDataException("HPKG: zstd chunk decompression failed", E);
                        }
                    }
                    if ((long)Result.Length != UncompressedLen)
                        throw new InvalidDataException("HPKG: decompressed chunk size mismatch");
                }
                ChunkCache[Index] = Result;
                return Result;
            }

            public byte[] Read(long Offset, long Size)
            {
                if ((Offset < 0) || (Size < 0) || (Offset > UncompressedSize) ||
                    (Size > UncompressedSize - Offset) || (Size > int.MaxValue))
                    throw new InvalidDataException("HPKG: heap read out of bounds");
                if (Size == 0)
                    return Array.Empty<byte>();

                byte[] Result = new byte[(int)Size];
                if (Compression == HpkgFormat.CompressionNone)
                {
                    Buffer.BlockCopy(Data, checked((int)(HeaderOffset + Offset)), Result, 0, (int)Size);
                    return Result;
                }

                int Dest = 0;
                long Position = Offset;
                long Remaining = Size;
                while (Remaining > 0)
                {
                    int ChunkIndex = (int)(Position / ChunkSize);
                    int InChunk = (int)(Position % ChunkSize);
                    byte[] Chunk = GetChunk(ChunkIndex);
                    int Take = (int)Math.Min(Remaining, Chunk.Length - InChunk);
                    if (Take <= 0)
                        throw new InvalidDataException("HPKG: invalid chunk stream");
                    Buffer.BlockCopy(Chunk, InChunk, Result, Dest, Take);
                    Dest += Take;
                    Position += Take;
                    Remaining -= Take;
                }
                return Result;
            }
        }

        private readonly byte[] Data;
        private readonly HeapReader Heap;
        private readonly Node Root;
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        public HpkgReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsHpkg(Data))
                throw new InvalidOperationException("Not a Haiku HPKG package");
            PackageSize = Data.Length;

            int HeaderSize = BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(4));
            ulong TotalSize = BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(8));
            int MinorVersion = BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(16));
            int Compression = BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(18));
            int ChunkSize = (int)BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(20));
            ulong CompressedHeapSize = BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(24));
            ulong UncompressedHeapSize = BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(32));
            uint AttributesLength = BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(40));
            uint AttributesStringsLength = BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(44));
            uint AttributesStringsCount = BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(48));
            ulong TOCLength = BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(56));
            ulong TOCStringsLength = BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(64));
            ulong TOCStringsCount = BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(72));

            if ((HeaderSize < HpkgFormat.HeaderSize) || (HeaderSize > Data.Length))
                throw new InvalidDataException("HPKG: invalid header size");
            if ((TotalSize != (ulong)Data.Length) ||
                ((ulong)HeaderSize + CompressedHeapSize != TotalSize))
                throw new InvalidDataException("HPKG: invalid total size");
            if ((CompressedHeapSize > int.MaxValue) || (UncompressedHeapSize > int.MaxValue))
                throw new NotSupportedException("HPKG: package heap too large for in-memory reader");
            if ((Compression != HpkgFormat.CompressionNone) &&
                (Compression != HpkgFormat.CompressionZlib) &&
                (Compression != HpkgFormat.CompressionZstd))
                throw new NotSupportedException("HPKG: unsupported heap compression " + Compression);
            if ((ChunkSize <= 0) || (ChunkSize != HpkgFormat.ChunkSize))
                throw new NotSupportedException("HPKG: unsupported heap chunk size " + ChunkSize);

            Heap = new HeapReader(Data, HeaderSize, Compression, ChunkSize,
                (long)CompressedHeapSize, (long)UncompressedHeapSize);
            ulong U = UncompressedHeapSize;
            if ((AttributesLength > U) || (TOCLength > U - AttributesLength))
                throw new InvalidDataException("HPKG: sections exceed heap");
            ulong AttrOffset = U - AttributesLength;
            ulong TOCOffset = AttrOffset - TOCLength;

            if (AttributesLength > int.MaxValue)
                throw new InvalidDataException("HPKG: package attributes section too large");
            if (TOCLength > int.MaxValue)
                throw new InvalidDataException("HPKG: TOC section too large");
            byte[] AttrSection = Heap.Read((long)AttrOffset, (long)AttributesLength);
            byte[] TOCSection = Heap.Read((long)TOCOffset, (long)TOCLength);

            var PackageAttrs = HpkgFormat.ParseAttributeSection(AttrSection,
                AttributesStringsLength, AttributesStringsCount);
            ReadPackageInfo(PackageAttrs);

            var TOC = HpkgFormat.ParseAttributeSection(TOCSection, TOCStringsLength, TOCStringsCount);

            Root = new Node
            {
                Kind = NodeKind.Directory,
                Name = "",
                Path = "",
                Permissions = 0x1ED
            };
            Nodes[""] = Root;
            foreach (var Entry in TOC)
            {
                if (Entry.Id != HpkgFormat.AttrDirectoryEntry)
                    continue;
                AddEntry(Root, Entry, 0);
            }
        }

        private void ReadPackageInfo(List<HpkgFormat.AttrNode> Attributes)
        {
            string Name = null, Summary = null, Description = null, Vendor = null, Packager = null;
            ulong Flags = 0, Arch = 0, Revision = 0;
            string Major = "", Minor = "", Micro = "", PreRelease = "";
            HpkgFormat.AttrNode Version = null;

            foreach (var Attr in Attributes)
            {
                switch (Attr.Id)
                {
                    case HpkgFormat.AttrPackageName: Name = Attr.StringValue; break;
                    case HpkgFormat.AttrPackageSummary: Summary = Attr.StringValue; break;
                    case HpkgFormat.AttrPackageDescription: Description = Attr.StringValue; break;
                    case HpkgFormat.AttrPackageVendor: Vendor = Attr.StringValue; break;
                    case HpkgFormat.AttrPackagePackager: Packager = Attr.StringValue; break;
                    case HpkgFormat.AttrPackageFlags: Flags = Attr.UIntValue; break;
                    case HpkgFormat.AttrPackageArchitecture: Arch = Attr.UIntValue; break;
                    case HpkgFormat.AttrPackageVersionMajor: Version = Attr; break;
                }
            }
            if (Version != null)
            {
                Major = Version.StringValue ?? "";
                var N = Version.FindDescendant(HpkgFormat.AttrPackageVersionMinor);
                if (N != null) Minor = N.StringValue ?? "";
                N = Version.FindDescendant(HpkgFormat.AttrPackageVersionMicro);
                if (N != null) Micro = N.StringValue ?? "";
                N = Version.FindDescendant(HpkgFormat.AttrPackageVersionPreRelease);
                if (N != null) PreRelease = N.StringValue ?? "";
                N = Version.FindDescendant(HpkgFormat.AttrPackageVersionRevision);
                if (N != null) Revision = N.UIntValue;
            }

            PackageNameField = Name ?? "";
            PackageSummaryField = Summary ?? "";
            PackageDescriptionField = Description ?? "";
            PackageVendorField = Vendor ?? "";
            PackagePackagerField = Packager ?? "";
            PackageFlagsField = (uint)Flags;
            ArchitectureField = (uint)Arch;
            PackageArchitectureText = ArchitectureName(Arch);
            PackageMajorField = Major;
            PackageMinorField = Minor;
            PackageMicroField = Micro;
            PackagePreField = PreRelease;
            RevisionField = Revision;
        }

        public string PackageName => PackageNameField;
        public string PackageSummary => PackageSummaryField;
        public string PackageDescription => PackageDescriptionField;
        public string PackageVendor => PackageVendorField;
        public string PackagePackager => PackagePackagerField;
        public string PackageArchitectureText { get; private set; }
        public string PackageVersionMajor => PackageMajorField;
        public string PackageVersionMinor => PackageMinorField;
        public string PackageVersionMicro => PackageMicroField;
        public string PackageVersionPreRelease => PackagePreField;
        public ulong PackageVersionRevision => RevisionField;
        public uint PackageArchitecture => ArchitectureField;
        public uint PackageFlags => PackageFlagsField;

        private string PackageNameField;
        private string PackageSummaryField;
        private string PackageDescriptionField;
        private string PackageVendorField;
        private string PackagePackagerField;
        private string PackageMajorField;
        private string PackageMinorField;
        private string PackageMicroField;
        private string PackagePreField;
        private ulong RevisionField;
        private uint ArchitectureField;
        private uint PackageFlagsField;

        private static string ArchitectureName(ulong Code)
        {
            switch (Code)
            {
                case 0: return "any";
                case 1: return "x86";
                case 2: return "x86_gcc2";
                case 3: return "source";
                case 4: return "x86_64";
                case 5: return "ppc";
                case 6: return "arm";
                case 7: return "m68k";
                case 8: return "sparc";
                case 9: return "arm64";
                case 10: return "riscv64";
                default: return "unknown(" + Code + ")";
            }
        }

        private Node AddEntry(Node Parent, HpkgFormat.AttrNode EntryAttr, int Depth)
        {
            if (Depth > 64)
                throw new InvalidDataException("HPKG: directory tree too deep");
            string Name = EntryAttr.StringValue;
            if (String.IsNullOrEmpty(Name) || (Name == ".") || (Name == "..") ||
                (Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0))
                throw new InvalidDataException("HPKG: invalid entry name '" + Name + "'");

            int FileType = HpkgFormat.FileTypeFile;
            bool HasPermissions = false;
            ulong Permissions = 0;
            long AT = -1, MT = -1, CT = -1;
            uint ATN = 0, MTN = 0, CTN = 0;
            HpkgFormat.RawRef FileData = null;
            string Symlink = null;
            var Xattrs = new Dictionary<string, HpkgFormat.RawRef>(StringComparer.Ordinal);

            foreach (var Attr in EntryAttr.Children)
            {
                switch (Attr.Id)
                {
                    case HpkgFormat.AttrFileType:
                        if (Attr.UIntValue > HpkgFormat.FileTypeSymlink)
                            throw new InvalidDataException("HPKG: invalid file type");
                        FileType = (int)Attr.UIntValue;
                        break;
                    case HpkgFormat.AttrFilePermissions:
                        Permissions = Attr.UIntValue;
                        HasPermissions = true;
                        break;
                    case HpkgFormat.AttrFileATime: AT = (long)Attr.UIntValue; break;
                    case HpkgFormat.AttrFileMTime: MT = (long)Attr.UIntValue; break;
                    case HpkgFormat.AttrFileCrTime: CT = (long)Attr.UIntValue; break;
                    case HpkgFormat.AttrFileATimeNanos: ATN = (uint)Attr.UIntValue; break;
                    case HpkgFormat.AttrFileMTimeNanos: MTN = (uint)Attr.UIntValue; break;
                    case HpkgFormat.AttrFileCrTimeNanos: CTN = (uint)Attr.UIntValue; break;
                    case HpkgFormat.AttrFileAttribute:
                    {
                        string XName = Attr.StringValue;
                        if (String.IsNullOrEmpty(XName) || (XName.IndexOf('\0') >= 0))
                            throw new InvalidDataException("HPKG: invalid attribute name");
                        HpkgFormat.RawRef Value = null;
                        foreach (var Child in Attr.Children)
                            if (Child.Id == HpkgFormat.AttrData)
                                Value = Child.Raw;
                        Xattrs[XName] = Value ?? HpkgFormat.RawRef.FromInline(Array.Empty<byte>());
                        break;
                    }
                    case HpkgFormat.AttrData:
                        FileData = Attr.Raw;
                        break;
                    case HpkgFormat.AttrSymlinkPath:
                        Symlink = Attr.StringValue ?? "";
                        break;
                }
            }

            NodeKind Kind;
            uint DefaultPermissions;
            switch (FileType)
            {
                case HpkgFormat.FileTypeFile:
                    Kind = NodeKind.File; DefaultPermissions = 0x1A4; break; // 0644
                case HpkgFormat.FileTypeDirectory:
                    Kind = NodeKind.Directory; DefaultPermissions = 0x1ED; break; // 0755
                default:
                    Kind = NodeKind.SymLink; DefaultPermissions = 0x1FF; break; // 0777
            }

            var Node = new Node
            {
                Kind = Kind,
                Name = Name,
                Path = (Parent.Path.Length == 0) ? Name : Parent.Path + "/" + Name,
                Permissions = (HasPermissions ? (uint)(Permissions & 0xFFF) : DefaultPermissions),
                Created = MakeTime(CT, CTN),
                Modified = MakeTime(MT, MTN),
                Data = (Kind == NodeKind.File) ? FileData : null,
                LinkTarget = (Kind == NodeKind.SymLink) ? (Symlink ?? "") : null,
                XattrRefs = (Xattrs.Count > 0) ? Xattrs : null
            };
            if (Nodes.ContainsKey(Node.Path))
                throw new InvalidDataException("HPKG: duplicate entry '" + Node.Path + "'");
            Nodes[Node.Path] = Node;
            Parent.Children.Add(Node);

            foreach (var Child in EntryAttr.Children)
            {
                if (Child.Id != HpkgFormat.AttrDirectoryEntry)
                    continue;
                AddEntry(Node, Child, Depth + 1);
            }
            return Node;
        }

        private static DateTime MakeTime(long Seconds, uint Nanos)
        {
            if (Seconds <= 0)
                return DateTime.MinValue;
            try
            {
                var Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                long Ticks = (long)(Nanos / 100);
                if ((Ticks < 0) || (Ticks > 9999999))
                    Ticks = 0;
                return Epoch.AddSeconds(Seconds).AddTicks(Ticks);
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
            var Builder = new StringBuilder();
            foreach (var Part in Path.Split('/'))
            {
                if ((Part.Length == 0) || (Part == "."))
                    continue;
                if (Part == "..")
                    return null;
                if (Builder.Length > 0)
                    Builder.Append('/');
                Builder.Append(Part);
            }
            return Builder.ToString();
        }

        private Node Resolve(string Path)
        {
            string Normalized = NormalizePath(Path);
            if (Normalized == null)
                return null;
            Nodes.TryGetValue(Normalized, out Node Node);
            return Node;
        }

        private byte[] ReadRaw(HpkgFormat.RawRef Ref)
        {
            if (Ref == null)
                return Array.Empty<byte>();
            try
            {
                if (!Ref.IsHeap)
                    return Ref.Inline ?? Array.Empty<byte>();
                return Heap.Read((long)Ref.Offset, (long)Ref.Size);
            }
            catch
            {
                IsComplete = false;
                return null;
            }
        }

        private Dictionary<string, byte[]> GetXattrs(Node Node)
        {
            if (Node.XattrRefs == null)
                return null;
            if (Node.Xattrs != null)
                return Node.Xattrs;
            var Result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var Pair in Node.XattrRefs)
            {
                byte[] Value = ReadRaw(Pair.Value);
                if (Value == null)
                    continue;
                Result[Pair.Key] = Value;
            }
            Node.Xattrs = Result;
            return (Result.Count > 0) ? Result : null;
        }

        public static bool IsHpkgHeader(byte[] Data, long ExpectedLength = -1)
        {
            if ((Data == null) || (Data.Length < HpkgFormat.HeaderSize))
                return false;
            for (int I = 0; I < 4; I++)
                if (Data[I] != HpkgFormat.Magic[I])
                    return false;
            int HeaderSize = BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(4));
            int Version = BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(6));
            ulong TotalSize = BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(8));
            int Compression = BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(18));
            uint ChunkSize = BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(20));
            ulong CompressedSize = BinaryPrimitives.ReadUInt64BigEndian(Data.AsSpan(24));
            if ((HeaderSize < HpkgFormat.HeaderSize) || (Version != HpkgFormat.FormatVersion))
                return false;
            if ((Compression != HpkgFormat.CompressionNone) &&
                (Compression != HpkgFormat.CompressionZlib) &&
                (Compression != HpkgFormat.CompressionZstd))
                return false;
            if ((ChunkSize != HpkgFormat.ChunkSize) || (TotalSize < (ulong)HeaderSize) ||
                ((ulong)HeaderSize + CompressedSize != TotalSize))
                return false;
            if ((ExpectedLength >= 0) && (TotalSize != (ulong)ExpectedLength))
                return false;
            return true;
        }

        public static bool IsHpkg(byte[] Data) =>
            IsHpkgHeader(Data, (Data != null) ? Data.Length : -1);

        public FilesystemEntry[] ReadDir(string Path)
        {
            Node Dir = Resolve(Path);
            if ((Dir == null) || (Dir.Kind != NodeKind.Directory))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>(Dir.Children.Count);
            foreach (var Child in Dir.Children)
            {
                FilesystemItemType Type;
                long Size = 0;
                switch (Child.Kind)
                {
                    case NodeKind.Directory: Type = FilesystemItemType.Directory; break;
                    case NodeKind.File:
                        Type = FilesystemItemType.File;
                        Size = (Child.Data != null) ? (long)Math.Min(Child.Data.Size, (ulong)uint.MaxValue) : 0;
                        break;
                    default:
                        Type = FilesystemItemType.SymLink;
                        Size = Encoding.UTF8.GetByteCount(Child.LinkTarget ?? "");
                        break;
                }
                var Entry = new FilesystemEntry(Type, Child.Path, 0, 0, Child.Permissions,
                    (uint)Math.Min(Size, uint.MaxValue))
                {
                    Created = Child.Created,
                    Modified = Child.Modified,
                    Xattrs = GetXattrs(Child)
                };
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.File))
                return null;
            return ReadRaw(Node.Data);
        }

        public string ReadLink(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.SymLink))
                return null;
            return Node.LinkTarget;
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = Root.Permissions & 0xFFF;
            return true;
        }

        public Dictionary<string, byte[]> GetRootXattrs() => null;

        public string GetDirectoryIdentity(string Path)
        {
            Node Node = Resolve(Path);
            if ((Node == null) || (Node.Kind != NodeKind.Directory))
                return null;
            return "hpkg:" + Node.Path;
        }
    }
}
