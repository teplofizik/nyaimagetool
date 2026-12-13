using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using DeviceChar = NyaFs.Filesystem.Universal.Items.Char;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFsBtrfs
{
    /// <summary>
    /// Builds a fresh, static Btrfs image (the "first clean snapshot"): one
    /// device, mixed data/metadata block groups, crc32c, NODATASUM file data,
    /// no free-space tree, no snapshots and no CoW history.
    /// </summary>
    public enum BtrfsCompression
    {
        None,
        Zlib,
        Lzo,
        Zstd
    }

    public sealed class BtrfsWriter : Writer
    {
        private const int SectorSize = 4096;
        private const ulong SuperblockOffset = 0x10000;
        private const ulong SystemStart = 1UL << 20;
        private const ulong SystemLength = 4UL << 20;
        private const ulong MixedStart = SystemStart + SystemLength;
        private const ulong Generation = 1;
        private const int InlineLimit = 2048;
        private const int MaxExtent = 128 << 20;
        private const int MaxCompressedExtent = 128 << 10;
        private const int DefaultNodeSize = 4096;
        private const long MinimumImageSize = 16L << 20;
        private const ulong SuperblockMirror1 = 0x4000000;
        private const ulong SuperblockMirror2 = 0x4000000000;
        private const int SuperblockSize = 4096;

        private sealed class BuildItem
        {
            public ulong ObjectId;
            public byte Type;
            public ulong Offset;
            public byte[] Data;

            public BuildItem(ulong ObjectId, byte Type, ulong Offset, byte[] Data)
            {
                this.ObjectId = ObjectId;
                this.Type = Type;
                this.Offset = Offset;
                this.Data = Data;
            }
        }

        private sealed class BlockInfo
        {
            public ulong Address;
            public byte Level;
            public ulong Owner;
        }

        private sealed class FsNode
        {
            public string Name;
            public bool IsDir;
            public FilesystemItemType Type;
            public byte[] Content;
            public uint User;
            public uint Group;
            public uint Mode;
            public ulong RDev;
            public DateTime Created;
            public DateTime Modified;
            public FsNode Parent;
            public readonly List<FsNode> Children = new();
            public readonly Dictionary<string, byte[]> Xattrs = new(StringComparer.Ordinal);

            /// <summary>Set on a second name of an inode: the node owns no inode or content.</summary>
            public FsNode LinkTo;

            /// <summary>Directory entries pointing at this inode (INODE_ITEM nlink).</summary>
            public uint Links = 1;

            public ulong Ino;
            public int Index;
        }

        private sealed class DataExtent
        {
            public ulong Ino;
            public ulong FileOffset;
            public ulong Disk;
            public ulong Length;      // uncompressed (sector-aligned) length
            public ulong DiskLength;  // bytes occupied on disk (aligned stored size)
            public byte Compression;
            public byte[] Stored;     // padded stored bytes when compressed, null for raw
            public byte[] Checksums;  // crc32c per 4096 of the stored bytes
        }

        private sealed class NoSpaceException : Exception
        {
            public NoSpaceException(string Message) : base(Message) { }
        }

        private readonly long VolumeBytes;
        private readonly string VolumeLabel;
        private readonly int NodeSize;
        private readonly BtrfsCompression CompressionMode;

        private byte[] FsData;

        public BtrfsWriter(long VolumeBytes, string VolumeLabel = null,
            int NodeSize = DefaultNodeSize, BtrfsCompression Compression = BtrfsCompression.None)
        {
            if ((NodeSize < 4096) || (NodeSize > 65536) || ((NodeSize & (NodeSize - 1)) != 0))
                throw new ArgumentOutOfRangeException(nameof(NodeSize));
            if (NodeSize != SectorSize)
                throw new ArgumentOutOfRangeException(nameof(NodeSize),
                    "Btrfs writer uses mixed block groups, which require nodesize == sectorsize (4096)");

            this.VolumeBytes = VolumeBytes;
            this.VolumeLabel = VolumeLabel ?? "";
            this.NodeSize = NodeSize;
            this.CompressionMode = Compression;
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public static long ImageSize(LinuxFilesystem Fs)
        {
            if (Fs.FsSize > 0)
                return (Fs.FsSize / SectorSize) * SectorSize;

            long Content = 0;
            long Items = 0;
            Iterate(Fs, N =>
            {
                Items++;
                // Every name of a hard-linked inode reports the same content, so this is a
                // conservative estimate; the writer still stores the payload once and grows the
                // image when it runs out of space.
                if ((N.Type == FilesystemItemType.File) || (N.Type == FilesystemItemType.HardLink))
                    Content += N.Content?.LongLength ?? 0;
            });

            long Meta = (8L << 20) + Items * 160;
            long Size = (long)MixedStart + Content + Meta;
            if (Size < MinimumImageSize)
                Size = MinimumImageSize;
            return (Size + (1L << 20) - 1) & ~((1L << 20) - 1);
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            if (!TryCollect(Fs, out var Root, out string Error))
            {
                NyaFs.Log.Error(0, Error);
                return false;
            }

            if (VolumeBytes <= 0)
            {
                NyaFs.Log.Error(0, "Btrfs image size must be positive");
                return false;
            }
            if (VolumeBytes > int.MaxValue - SectorSize)
            {
                NyaFs.Log.Error(0, "Btrfs images larger than 2 GiB are not supported");
                return false;
            }
            if (VolumeBytes < (long)MixedStart + (4L << 20))
            {
                NyaFs.Log.Error(0, "Btrfs image is too small (need at least 13 MiB)");
                return false;
            }
            if (Encoding.UTF8.GetByteCount(VolumeLabel) > 255)
            {
                NyaFs.Log.Error(0, "Btrfs label is longer than 255 bytes");
                return false;
            }

            _ = Root;
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryCollect(Fs, out _, out string Error))
                throw new InvalidOperationException(Error);

            long Total = VolumeBytes;
            for (int Attempt = 0; Attempt < 10; Attempt++)
            {
                try
                {
                    FsData = Build(Fs, Total);
                    return;
                }
                catch (NoSpaceException E)
                {
                    if (Fs.FsSize > 0)
                        throw new InvalidOperationException(E.Message);
                    if (Total > (int.MaxValue / 2))
                        throw new InvalidOperationException(E.Message);
                    Total *= 2;
                }
            }

            throw new InvalidOperationException("Btrfs image is too small for the requested files");
        }

        private static void Iterate(LinuxFilesystem Fs, Action<FsNode> Callback)
        {
            foreach (var Item in Fs.Fs.Root.Items)
                IterateItem(Item, Callback);
        }

        private static void IterateItem(FilesystemItem Item, Action<FsNode> Callback)
        {
            if (Item is Dir Dir)
            {
                foreach (var Child in Dir.Items)
                    IterateItem(Child, Callback);
            }
            else
            {
                Callback(new FsNode
                {
                    Type = Item.ItemType,
                    Content = (Item as FsFile)?.Content,
                    User = Item.User,
                    Group = Item.Group,
                    Mode = Item.Mode,
                    Created = Item.Created,
                    Modified = Item.Modified
                });
            }
        }

        private bool TryCollect(LinuxFilesystem Fs, out FsNode Root, out string Error)
        {
            Root = null;
            Error = null;

            if (Fs.FsSize > int.MaxValue - SectorSize)
            {
                Error = "Btrfs images larger than 2 GiB are not supported";
                return false;
            }

            Root = new FsNode
            {
                Name = "",
                IsDir = true,
                Type = FilesystemItemType.Directory,
                User = Fs.Fs.Root.User,
                Group = Fs.Fs.Root.Group,
                Mode = Fs.Fs.Root.Mode & 0xFFF,
                Created = Fs.Fs.Root.Created,
                Modified = Fs.Fs.Root.Modified
            };
            foreach (var X in Fs.Fs.Root.Xattrs)
                Root.Xattrs[X.Key] = X.Value;

            if (!CheckXattrs(Root, ref Error))
                return false;

            return CollectDir(Fs.Fs.Root, Root, new Dictionary<ulong, FsNode>(), ref Error);
        }

        private bool CheckXattrs(FsNode Node, ref string Error)
        {
            foreach (var X in Node.Xattrs)
            {
                int NameLength = Encoding.UTF8.GetByteCount(X.Key);
                if ((NameLength == 0) || (NameLength > 255))
                {
                    Error = "Btrfs xattr name must be 1..255 bytes: " + X.Key;
                    return false;
                }

                int ValueLength = X.Value?.Length ?? 0;
                if (ValueLength > 65535)
                {
                    Error = $"Btrfs xattr '{X.Key}' value is larger than 65535 bytes";
                    return false;
                }
                if (BtrfsFormat.HeaderSize + 25 + 30 + NameLength + ValueLength > NodeSize)
                {
                    Error = $"Btrfs xattr '{X.Key}' does not fit in a tree block";
                    return false;
                }
            }
            return true;
        }

        private bool CollectDir(Dir Dir, FsNode Parent, Dictionary<ulong, FsNode> Hardlinks,
            ref string Error)
        {
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Dir.Items)
            {
                string Name = Item.ShortFilename;
                if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                {
                    Error = "Btrfs entries must have a non-empty name";
                    return false;
                }
                if (Encoding.UTF8.GetByteCount(Name) > 255)
                {
                    Error = $"Btrfs name is longer than 255 bytes: {Name}";
                    return false;
                }
                if (!Names.Add(Name))
                {
                    Error = $"Btrfs duplicate name: {Name}";
                    return false;
                }

                // Directories cannot be hard linked in Btrfs; refuse instead of writing a copy
                // with a shared inode number (which would corrupt the tree).
                if ((Item.ItemType == FilesystemItemType.Directory) && Item.HardlinkId.HasValue)
                {
                    Error = $"Btrfs hard links of directories are not supported: {Name}";
                    return false;
                }

                // A hard link is a second name of an inode that was already collected: it only
                // adds a directory entry and an inode reference. Its own metadata, content and
                // xattrs are ignored - everything comes from the first name.
                if ((Item.ItemType != FilesystemItemType.Directory) && Item.HardlinkId.HasValue &&
                    Hardlinks.TryGetValue(Item.HardlinkId.Value, out var First))
                {
                    Parent.Children.Add(new FsNode
                    {
                        Name = Name,
                        Type = First.Type,
                        User = First.User,
                        Group = First.Group,
                        Mode = First.Mode,
                        Parent = Parent,
                        LinkTo = First
                    });
                    continue;
                }

                var Node = new FsNode
                {
                    Name = Name,
                    Type = Item.ItemType,
                    User = Item.User,
                    Group = Item.Group,
                    Mode = Item.Mode & 0xFFF,
                    Created = Item.Created,
                    Modified = Item.Modified,
                    Parent = Parent
                };
                foreach (var X in Item.Xattrs)
                    Node.Xattrs[X.Key] = X.Value;
                if (!CheckXattrs(Node, ref Error))
                    return false;

                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Node.IsDir = true;
                        Parent.Children.Add(Node);
                        if (!CollectDir((Dir)Item, Node, Hardlinks, ref Error))
                            return false;
                        break;

                    case FilesystemItemType.File:
                    case FilesystemItemType.HardLink:
                        Node.Content = (Item as FsFile)?.Content ?? Array.Empty<byte>();
                        Parent.Children.Add(Node);
                        break;

                    case FilesystemItemType.SymLink:
                        Node.Content = Encoding.UTF8.GetBytes((Item as SymLink)?.Target ?? "");
                        Parent.Children.Add(Node);
                        break;

                    case FilesystemItemType.Character:
                        {
                            var Device = Item as DeviceChar;
                            Node.RDev = Device == null ? 0 :
                                (((ulong)Device.Major << 20) | ((ulong)Device.Minor & 0xFFFFF));
                            Parent.Children.Add(Node);
                            break;
                        }

                    case FilesystemItemType.Block:
                        {
                            var Device = Item as Block;
                            Node.RDev = Device == null ? 0 :
                                (((ulong)Device.Major << 20) | ((ulong)Device.Minor & 0xFFFFF));
                            Parent.Children.Add(Node);
                            break;
                        }

                    case FilesystemItemType.Fifo:
                    case FilesystemItemType.Socket:
                        Parent.Children.Add(Node);
                        break;

                    default:
                        Error = $"Btrfs has no entry type for {Item.ItemType} ({Name})";
                        return false;
                }

                if (Item.HardlinkId.HasValue)
                    Hardlinks[Item.HardlinkId.Value] = Node;
            }

            return true;
        }

        private byte[] Build(LinuxFilesystem Fs, long Total)
        {
            if ((Total < (long)MixedStart + SectorSize) || (Total > int.MaxValue - SectorSize))
                throw new NoSpaceException("Btrfs image is too small or too large");

            if (!TryCollect(Fs, out var Root, out string Error))
                throw new InvalidOperationException(Error);

            var FsNodes = new List<FsNode>();
            AssignInodes(Root, FsNodes);

            var Image = new ImageWriter((int)Total, NodeSize, FsId, ChunkId);
            ulong MixLength = (ulong)Total - MixedStart;

            // Chunk tree in the system chunk.
            Image.Reset(SystemStart + (ulong)NodeSize);
            var ChunkItems = new List<BuildItem>
            {
                new(1, BtrfsFormat.KeyDevItem, 1, DevItem((ulong)Total, SystemLength + MixLength)),
                new(BtrfsFormat.FirstChunkTreeObjectid, BtrfsFormat.KeyChunkItem, SystemStart,
                    ChunkItem(SystemStart, SystemLength, BtrfsFormat.ChunkTypeSystem, 4096, 0)),
                new(BtrfsFormat.FirstChunkTreeObjectid, BtrfsFormat.KeyChunkItem, MixedStart,
                    ChunkItem(MixedStart, MixLength, BtrfsFormat.ChunkTypeData |
                        BtrfsFormat.ChunkTypeMetadata, 65536, 1))
            };
            var ChunkRoot = Image.Pack(ChunkItems, BtrfsFormat.ChunkTreeObjectid);
            var ChunkBlocks = Image.BlocksOf(BtrfsFormat.ChunkTreeObjectid);

            // First fs pass: block count only (data addresses do not change sizes).
            Image.Blocks.Clear();
            foreach (var Block in ChunkBlocks)
                Image.Blocks.Add(Block);
            Image.Reset(MixedStart);
            var FsProbe = BuildFsItems(FsNodes, 0, out _, out _);
            Image.Pack(FsProbe, BtrfsFormat.FsTreeObjectid);
            ulong FsEnd = Image.Cursor;
            int FsBlockCount = Image.BlocksOf(BtrfsFormat.FsTreeObjectid).Count;

            ulong RootAddress = FsEnd;
            int CsumBlocks = 1;
            int ExtentBlocks = 1;
            byte[] ExtentLevels = { 0 };
            ulong RootRoot = 0;
            byte RootLevel = 0;
            ulong DevRoot = 0, CsumRoot = 0, UuidRoot = 0, RelocRoot = 0;
            byte DevLevel = 0, CsumLevel = 0, UuidLevel = 0, RelocLevel = 0;
            List<DataExtent> Extents = null;
            ulong DataEnd = 0;
            ulong ExtentAddress = 0;
            ulong DataAddressFinal = 0;

            for (int Iteration = 0; Iteration < 30; Iteration++)
            {
                ulong DevAddress = RootAddress + (ulong)NodeSize;
                ulong CsumAddress = DevAddress + (ulong)NodeSize;
                ulong UuidAddress = CsumAddress + (ulong)CsumBlocks * (ulong)NodeSize;
                ulong RelocAddress = UuidAddress + (ulong)NodeSize;
                ulong ExtentAddressNow = RelocAddress + (ulong)NodeSize;
                ulong DataAddress = ExtentAddressNow + (ulong)ExtentBlocks * (ulong)NodeSize;

                Image.Blocks.Clear();
                foreach (var Block in ChunkBlocks)
                    Image.Blocks.Add(Block);
                Image.Reset(MixedStart);
                var FsItems = BuildFsItems(FsNodes, DataAddress, out Extents, out DataEnd);
                ulong FsRoot2 = Image.Pack(FsItems, BtrfsFormat.FsTreeObjectid);
                if (Image.Cursor != FsEnd)
                    throw new InvalidOperationException("Btrfs: fs tree layout is unstable");
                var FsBlocks = Image.BlocksOf(BtrfsFormat.FsTreeObjectid);
                byte FsLevel = (byte)Image.LastLevel(BtrfsFormat.FsTreeObjectid);

                Image.Reset(DevAddress);
                var DevItems = new List<BuildItem>
                {
                    new(1, BtrfsFormat.KeyDevExtent, SystemStart,
                        DevExtent(SystemStart, SystemLength)),
                    new(1, BtrfsFormat.KeyDevExtent, MixedStart,
                        DevExtent(MixedStart, MixLength))
                };
                DevRoot = Image.Pack(DevItems, BtrfsFormat.DevTreeObjectid);
                DevLevel = (byte)Image.LastLevel(BtrfsFormat.DevTreeObjectid);
                if (Image.Cursor != CsumAddress)
                    throw new NoSpaceException("Btrfs: device tree does not fit its slot");

                Image.Reset(CsumAddress);
                CsumRoot = Image.Pack(BuildCsumItems(Extents), BtrfsFormat.CsumTreeObjectid);
                CsumLevel = (byte)Image.LastLevel(BtrfsFormat.CsumTreeObjectid);
                var CsumBlocksInfo = Image.BlocksOf(BtrfsFormat.CsumTreeObjectid);
                int CsumBlocksNow = CsumBlocksInfo.Count;
                if (Image.Cursor != UuidAddress)
                {
                    CsumBlocks = CsumBlocksNow;
                    continue;
                }

                byte[] FsIdBytes = FsId;
                Image.Reset(UuidAddress);
                var UuidItems = new List<BuildItem>
                {
                    new(ReadU64(FsIdBytes, 0), BtrfsFormat.KeyUuidSubvol, ReadU64(FsIdBytes, 8),
                        PutU64(BtrfsFormat.FsTreeObjectid))
                };
                UuidRoot = Image.Pack(UuidItems, BtrfsFormat.UuidTreeObjectid);
                UuidLevel = (byte)Image.LastLevel(BtrfsFormat.UuidTreeObjectid);
                if (Image.Cursor != RelocAddress)
                    throw new NoSpaceException("Btrfs: uuid tree does not fit its slot");

                Image.Reset(RelocAddress);
                var RelocItems = new List<BuildItem>
                {
                    new(BtrfsFormat.FirstFreeObjectid, BtrfsFormat.KeyInodeItem, 0,
                        InodeItem(0, (ulong)NodeSize, 0x41ED, 0, 0, 0, 0, default, default)),
                    new(BtrfsFormat.FirstFreeObjectid, BtrfsFormat.KeyInodeRef,
                        BtrfsFormat.FirstFreeObjectid,
                        InodeRef(0, ".."))
                };
                RelocRoot = Image.Pack(RelocItems, BtrfsFormat.DataRelocTreeObjectid);
                RelocLevel = (byte)Image.LastLevel(BtrfsFormat.DataRelocTreeObjectid);
                if (Image.Cursor != ExtentAddressNow)
                    throw new NoSpaceException("Btrfs: data reloc tree does not fit its slot");

                var RootItems = new List<BuildItem>
                {
                    new(BtrfsFormat.ExtentTreeObjectid, BtrfsFormat.KeyRootItem, 0,
                        RootItem(ExtentAddressNow +
                            (ulong)(ExtentBlocks - 1) * (ulong)NodeSize,
                            (byte)MaxLevel(ExtentLevels),
                            (ulong)ExtentBlocks * (ulong)NodeSize, 0, null)),
                    new(BtrfsFormat.DevTreeObjectid, BtrfsFormat.KeyRootItem, 0,
                        RootItem(DevRoot, DevLevel, (ulong)NodeSize, 0, null)),
                    new(BtrfsFormat.FsTreeObjectid, BtrfsFormat.KeyInodeRef,
                        BtrfsFormat.RootTreeDirObjectid, InodeRef(0, "default")),
                    new(BtrfsFormat.FsTreeObjectid, BtrfsFormat.KeyRootItem, 0,
                        RootItem(FsRoot2, FsLevel, (ulong)FsBlocks.Count * (ulong)NodeSize, 256, FsId)),
                    new(BtrfsFormat.RootTreeDirObjectid, BtrfsFormat.KeyInodeItem, 0,
                        InodeItem(0, (ulong)NodeSize, 0x41ED, 0, 0, 0, 0, default, default)),
                    new(BtrfsFormat.RootTreeDirObjectid, BtrfsFormat.KeyInodeRef,
                        BtrfsFormat.RootTreeDirObjectid, InodeRef(0, "..")),
                    new(BtrfsFormat.RootTreeDirObjectid, BtrfsFormat.KeyDirItem,
                        NameHash("default"), DirValue(BtrfsFormat.FsTreeObjectid,
                            BtrfsFormat.KeyRootItem, ulong.MaxValue, "default",
                            BtrfsFormat.FtDir)),
                    new(BtrfsFormat.CsumTreeObjectid, BtrfsFormat.KeyRootItem, 0,
                        RootItem(CsumRoot, CsumLevel, (ulong)CsumBlocksNow * (ulong)NodeSize, 0, null)),
                    new(BtrfsFormat.UuidTreeObjectid, BtrfsFormat.KeyRootItem, 0,
                        RootItem(UuidRoot, UuidLevel, (ulong)NodeSize, 0, null)),
                    new(BtrfsFormat.DataRelocTreeObjectid, BtrfsFormat.KeyRootItem, 0,
                        RootItem(RelocRoot, RelocLevel, (ulong)NodeSize, 256, null))
                };

                Image.Reset(RootAddress);
                Image.Blocks.Clear();
                foreach (var Block in ChunkBlocks)
                    Image.Blocks.Add(Block);
                foreach (var Block in FsBlocks)
                    Image.Blocks.Add(Block);
                RootRoot = Image.Pack(RootItems, BtrfsFormat.RootTreeObjectid);
                RootLevel = (byte)Image.LastLevel(BtrfsFormat.RootTreeObjectid);
                if (Image.Cursor != DevAddress)
                    throw new NoSpaceException("Btrfs: root tree does not fit its slot");

                var ExtentBlocksInfo = new List<BlockInfo>();
                for (int I = 0; I < ExtentBlocks; I++)
                    ExtentBlocksInfo.Add(new BlockInfo
                    {
                        Address = ExtentAddressNow + (ulong)I * (ulong)NodeSize,
                        Level = ExtentLevels[I],
                        Owner = BtrfsFormat.ExtentTreeObjectid
                    });

                var MetadataBlocks = new List<BlockInfo>();
                MetadataBlocks.AddRange(ChunkBlocks);
                MetadataBlocks.AddRange(FsBlocks);
                MetadataBlocks.Add(new BlockInfo
                {
                    Address = RootRoot,
                    Level = RootLevel,
                    Owner = BtrfsFormat.RootTreeObjectid
                });
                MetadataBlocks.Add(new BlockInfo
                {
                    Address = DevRoot,
                    Level = DevLevel,
                    Owner = BtrfsFormat.DevTreeObjectid
                });
                MetadataBlocks.AddRange(CsumBlocksInfo);
                MetadataBlocks.Add(new BlockInfo
                {
                    Address = UuidRoot,
                    Level = UuidLevel,
                    Owner = BtrfsFormat.UuidTreeObjectid
                });
                MetadataBlocks.Add(new BlockInfo
                {
                    Address = RelocRoot,
                    Level = RelocLevel,
                    Owner = BtrfsFormat.DataRelocTreeObjectid
                });
                MetadataBlocks.AddRange(ExtentBlocksInfo);

                ulong MixedDataBytes = 0;
                foreach (var Extent in Extents)
                    MixedDataBytes += Extent.DiskLength;
                ulong MixedUsed = (ulong)(FsBlockCount + 4 + CsumBlocksNow + ExtentBlocks) *
                    (ulong)NodeSize + MixedDataBytes;
                var ExtentItems = BuildExtentItems(ChunkBlocks, MetadataBlocks,
                    MixedUsed, Extents, MixLength);

                Image.Reset(ExtentAddressNow);
                Image.KeepOnly(BtrfsFormat.ChunkTreeObjectid, BtrfsFormat.FsTreeObjectid,
                    BtrfsFormat.RootTreeObjectid, BtrfsFormat.DevTreeObjectid,
                    BtrfsFormat.CsumTreeObjectid, BtrfsFormat.UuidTreeObjectid,
                    BtrfsFormat.DataRelocTreeObjectid);
                Image.Pack(ExtentItems, BtrfsFormat.ExtentTreeObjectid);
                var ExtentBlocksResult = Image.BlocksOf(BtrfsFormat.ExtentTreeObjectid);
                byte[] NewLevels = new byte[ExtentBlocksResult.Count];
                for (int I = 0; I < NewLevels.Length; I++)
                    NewLevels[I] = ExtentBlocksResult[I].Level;

                bool Stable = (CsumBlocksNow == CsumBlocks) &&
                    (NewLevels.Length == ExtentBlocks) &&
                    SameLevels(NewLevels, ExtentLevels);
                CsumBlocks = CsumBlocksNow;
                ExtentBlocks = NewLevels.Length;
                ExtentLevels = NewLevels;
                ExtentAddress = ExtentAddressNow;
                DataAddressFinal = DataAddress;
                if (Stable)
                    break;
            }

            // Data: copy the stored (possibly compressed) extent bytes.
            var ContentByIno = new Dictionary<ulong, byte[]>();
            foreach (var Node in FsNodes)
                if (!Node.IsDir && (Node.Content != null) && (Node.Content.Length > InlineLimit))
                    ContentByIno[Node.Ino] = Node.Content;

            foreach (var Extent in Extents)
            {
                if (Extent.Stored != null)
                {
                    Array.Copy(Extent.Stored, 0, Image.Data, (long)Extent.Disk,
                        (long)Extent.DiskLength);
                    continue;
                }
                if (!ContentByIno.TryGetValue(Extent.Ino, out var Content))
                    continue;
                long FileOffset = (long)Extent.FileOffset;
                long Length = Math.Min((long)Extent.Length,
                    Content.LongLength - FileOffset);
                if (Length > 0)
                    Array.Copy(Content, FileOffset, Image.Data, (long)Extent.Disk, Length);
            }

            ulong SystemUsed = (ulong)ChunkBlocks.Count * (ulong)NodeSize;
            ulong FinalDataBytes = 0;
            foreach (var Extent in Extents)
                FinalDataBytes += Extent.DiskLength;
            ulong MixedUsedFinal = (ulong)(FsBlockCount + 4 + CsumBlocks + ExtentBlocks) *
                (ulong)NodeSize + FinalDataBytes;

            Image.WriteSuperblock(SuperblockOffset, RootRoot, RootLevel, ChunkRoot,
                (byte)Image.LastLevel(BtrfsFormat.ChunkTreeObjectid), (ulong)Total,
                SystemUsed + MixedUsedFinal, VolumeLabel, FsId,
                DevItem((ulong)Total, SystemLength + MixLength),
                ChunkItem(SystemStart, SystemLength, BtrfsFormat.ChunkTypeSystem, 4096, 0));

            FsData = Image.Data;
            return Image.Data;
        }

        private static int MaxLevel(byte[] Levels)
        {
            int Result = 0;
            foreach (byte L in Levels)
                if (L > Result)
                    Result = L;
            return Result;
        }

        private static bool SameLevels(byte[] A, byte[] B)
        {
            if (A.Length != B.Length)
                return false;
            for (int I = 0; I < A.Length; I++)
                if (A[I] != B[I])
                    return false;
            return true;
        }

        private List<BuildItem> BuildCsumItems(List<DataExtent> Extents)
        {
            var Items = new List<BuildItem>();
            int MaxChecksums = Math.Max(1,
                (NodeSize - BtrfsFormat.HeaderSize - 25 - 32) / 4);
            foreach (var Extent in Extents)
            {
                if ((Extent.Checksums == null) || (Extent.Checksums.Length == 0))
                    continue;
                int Count = Extent.Checksums.Length / 4;
                for (int Start = 0; Start < Count; Start += MaxChecksums)
                {
                    int Take = Math.Min(MaxChecksums, Count - Start);
                    var Data = new byte[Take * 4];
                    Array.Copy(Extent.Checksums, Start * 4, Data, 0, Data.Length);
                    Items.Add(new BuildItem(BtrfsFormat.ExtentCsumObjectid,
                        BtrfsFormat.KeyExtentCsum,
                        Extent.Disk + (ulong)Start * (ulong)SectorSize, Data));
                }
            }
            return Items;
        }

        private List<BuildItem> BuildExtentItems(List<BlockInfo> ChunkBlocks,
            List<BlockInfo> MetadataBlocks, ulong MixedUsed, List<DataExtent> Extents,
            ulong MixLength)
        {
            var Items = new List<BuildItem>();
            ulong SystemUsed = (ulong)ChunkBlocks.Count * (ulong)NodeSize;

            Items.Add(new BuildItem(SystemStart, BtrfsFormat.KeyBlockGroupItem, SystemLength,
                BlockGroupItem(SystemUsed, BtrfsFormat.ChunkTypeSystem)));
            Items.Add(new BuildItem(MixedStart, BtrfsFormat.KeyBlockGroupItem, MixLength,
                BlockGroupItem(MixedUsed, BtrfsFormat.ChunkTypeData |
                    BtrfsFormat.ChunkTypeMetadata)));

            AddMetadata(Items, MetadataBlocks);

            foreach (var Extent in Extents)
                Items.Add(new BuildItem(Extent.Disk, BtrfsFormat.KeyExtentItem,
                    Extent.DiskLength, ExtentItem(Extent.Ino, Extent.FileOffset)));

            return Items;
        }

        private static void AddMetadata(List<BuildItem> Items, List<BlockInfo> Blocks)
        {
            foreach (var Block in Blocks)
                Items.Add(MetadataItem(Block.Address, Block.Level, Block.Owner));
        }

        private static BuildItem MetadataItem(ulong Address, int Level, ulong Owner)
        {
            var Data = new byte[33];
            WriteU64(Data, 0, 1);
            WriteU64(Data, 8, Generation);
            WriteU64(Data, 16, BtrfsFormat.ExtentFlagTreeBlock);
            Data[24] = BtrfsFormat.KeyTreeBlockRef;
            WriteU64(Data, 25, Owner);
            return new BuildItem(Address, BtrfsFormat.KeyMetadataItem, (ulong)Level, Data);
        }

        private static byte[] ExtentItem(ulong Ino, ulong FileOffset)
        {
            var Data = new byte[53];
            WriteU64(Data, 0, 1);
            WriteU64(Data, 8, Generation);
            WriteU64(Data, 16, BtrfsFormat.ExtentFlagData);
            Data[24] = BtrfsFormat.KeyExtentDataRef;
            WriteU64(Data, 25, BtrfsFormat.FsTreeObjectid);
            WriteU64(Data, 33, Ino);
            WriteU64(Data, 41, FileOffset);
            WriteU32(Data, 49, 1);
            return Data;
        }

        private static byte[] BlockGroupItem(ulong Used, ulong Flags)
        {
            var Data = new byte[24];
            WriteU64(Data, 0, Used);
            WriteU64(Data, 8, BtrfsFormat.FirstFreeObjectid);
            WriteU64(Data, 16, Flags);
            return Data;
        }

        private static void AssignInodes(FsNode Root, List<FsNode> Nodes)
        {
            Root.Ino = BtrfsFormat.FirstFreeObjectid;
            Nodes.Add(Root);
            ulong Next = BtrfsFormat.FirstFreeObjectid + 1;
            AssignChildren(Root, Nodes, ref Next);

            // nlink is the number of directory entries that point at the inode. The traversal
            // order (and therefore the order of the names) does not matter, so the count is
            // collected in a second pass.
            foreach (var Node in Nodes)
                if (Node.LinkTo != null)
                    Node.LinkTo.Links++;
        }

        private static void AssignChildren(FsNode Parent, List<FsNode> Nodes, ref ulong Next)
        {
            Parent.Children.Sort((A, B) => StringComparer.Ordinal.Compare(A.Name, B.Name));
            int Index = 2;
            foreach (var Child in Parent.Children)
            {
                Child.Index = Index++;
                Nodes.Add(Child);

                // A second name of an inode shares the target inode and its data: it only needs
                // its own directory entries and inode reference.
                if (Child.LinkTo != null)
                    continue;

                Child.Ino = Next++;
                if (Child.IsDir)
                    AssignChildren(Child, Nodes, ref Next);
            }
        }

        private List<BuildItem> BuildFsItems(List<FsNode> Nodes, ulong DataAddress,
            out List<DataExtent> Extents, out ulong DataEnd)
        {
            Extents = new List<DataExtent>();
            var Items = new List<BuildItem>();

            var Root = Nodes[0];
            ulong RootDirSize = 0;
            foreach (var Child in Root.Children)
                RootDirSize += (ulong)Encoding.UTF8.GetByteCount(Child.Name);

            Items.Add(new BuildItem(Root.Ino, BtrfsFormat.KeyInodeItem, 0,
                InodeItem(2 * RootDirSize, 0, ModeOf(Root), Root.User, Root.Group, 0, 0,
                    Root.Created, Root.Modified, Root.Links)));
            Items.Add(new BuildItem(Root.Ino, BtrfsFormat.KeyInodeRef, Root.Ino,
                InodeRef(0, "..")));
            AddXattrItems(Items, Root.Ino, Root.Xattrs);

            // INODE_REF key = (inode, parent), so every name of one inode inside the same parent
            // ends up in a single item whose value is a list of (index, name) records.
            var Refs = new Dictionary<(ulong Ino, ulong Parent), List<byte>>();

            ulong Cursor = DataAddress;

            foreach (var Node in Nodes)
            {
                if (Node.Parent == null)
                    continue;

                ulong Target = (Node.LinkTo != null) ? Node.LinkTo.Ino : Node.Ino;
                byte Ft = FileTypeOf(Node.Type);
                Items.Add(new BuildItem(Node.Parent.Ino, BtrfsFormat.KeyDirItem,
                    NameHash(Node.Name), DirValue(Target, BtrfsFormat.KeyInodeItem, 0,
                        Node.Name, Ft)));
                Items.Add(new BuildItem(Node.Parent.Ino, BtrfsFormat.KeyDirIndex,
                    (ulong)Node.Index, DirValue(Target, BtrfsFormat.KeyInodeItem, 0,
                        Node.Name, Ft)));
                AddInodeRef(Refs, Target, Node.Parent.Ino, Node.Index, Node.Name);

                // A hard link shares the inode, its content, xattrs and timestamps.
                if (Node.LinkTo != null)
                    continue;

                AddXattrItems(Items, Node.Ino, Node.Xattrs);

                if (Node.IsDir)
                {
                    ulong DirSize = 0;
                    foreach (var Child in Node.Children)
                        DirSize += (ulong)Encoding.UTF8.GetByteCount(Child.Name);
                    Items.Add(new BuildItem(Node.Ino, BtrfsFormat.KeyInodeItem, 0,
                        InodeItem(2 * DirSize, 0, ModeOf(Node), Node.User, Node.Group, 0, 0,
                            Node.Created, Node.Modified, Node.Links)));
                    continue;
                }

                byte[] Content = Node.Content ?? Array.Empty<byte>();
                uint Flags = 0;

                if ((Node.Type == FilesystemItemType.Character) ||
                    (Node.Type == FilesystemItemType.Block))
                {
                    Items.Add(new BuildItem(Node.Ino, BtrfsFormat.KeyInodeItem, 0,
                        InodeItem(0, 0, ModeOf(Node), Node.User, Node.Group, Node.RDev, 0,
                            Node.Created, Node.Modified, Node.Links)));
                    continue;
                }

                if ((Node.Type == FilesystemItemType.Fifo) ||
                    (Node.Type == FilesystemItemType.Socket))
                {
                    Items.Add(new BuildItem(Node.Ino, BtrfsFormat.KeyInodeItem, 0,
                        InodeItem(0, 0, ModeOf(Node), Node.User, Node.Group, 0, 0,
                            Node.Created, Node.Modified, Node.Links)));
                    continue;
                }

                if (Content.Length == 0)
                {
                    Items.Add(new BuildItem(Node.Ino, BtrfsFormat.KeyInodeItem, 0,
                        InodeItem(0, 0, ModeOf(Node), Node.User, Node.Group, 0, 0,
                            Node.Created, Node.Modified, Node.Links)));
                    continue;
                }

                if (Content.Length <= InlineLimit)
                {
                    Items.Add(new BuildItem(Node.Ino, BtrfsFormat.KeyInodeItem, 0,
                        InodeItem((ulong)Content.Length, (ulong)Content.Length, ModeOf(Node),
                            Node.User, Node.Group, 0, Flags, Node.Created, Node.Modified,
                            Node.Links)));
                    Items.Add(new BuildItem(Node.Ino, BtrfsFormat.KeyExtentData, 0,
                        InlineExtent(Content)));
                    continue;
                }

                ulong Allocated = Align((ulong)Content.Length);
                var Input = new byte[Allocated];
                Array.Copy(Content, 0, Input, 0, Content.Length);
                Items.Add(new BuildItem(Node.Ino, BtrfsFormat.KeyInodeItem, 0,
                    InodeItem((ulong)Content.Length, Allocated, ModeOf(Node),
                        Node.User, Node.Group, 0, Flags, Node.Created, Node.Modified,
                        Node.Links)));

                ulong FileOffset = 0;
                ulong ReadOffset = 0;
                while (ReadOffset < Allocated)
                {
                    Cursor = SkipReserved(Cursor);
                    ulong Limit = (CompressionMode == BtrfsCompression.None)
                        ? (ulong)MaxExtent : (ulong)MaxCompressedExtent;
                    ulong Reserved = NextReservedStart(Cursor);
                    if (Reserved > Cursor)
                        Limit = Math.Min(Limit, Reserved - Cursor);

                    ulong ChunkLength = Math.Min(Limit, Allocated - ReadOffset);
                    var Slice = new byte[ChunkLength];
                    Array.Copy(Input, (long)ReadOffset, Slice, 0, (long)ChunkLength);

                    CompressChunk(Slice, out byte Compression, out byte[] Stored,
                        out ulong DiskLength);
                    byte[] StoredData = Stored ?? Slice;

                    ulong Disk = Cursor;
                    Items.Add(new BuildItem(Node.Ino, BtrfsFormat.KeyExtentData, FileOffset,
                        RegularExtent(Disk, DiskLength, ChunkLength, Compression)));
                    Extents.Add(new DataExtent
                    {
                        Ino = Node.Ino,
                        FileOffset = FileOffset,
                        Disk = Disk,
                        Length = ChunkLength,
                        DiskLength = DiskLength,
                        Compression = Compression,
                        Stored = Stored,
                        Checksums = ChecksumsOf(StoredData)
                    });
                    Cursor += DiskLength;
                    ReadOffset += ChunkLength;
                    FileOffset += ChunkLength;
                }
            }

            foreach (var Ref in Refs)
                Items.Add(new BuildItem(Ref.Key.Ino, BtrfsFormat.KeyInodeRef, Ref.Key.Parent,
                    Ref.Value.ToArray()));

            DataEnd = Cursor;
            return Items;
        }

        /// <summary>
        /// Adds one INODE_REF record. Several names of the same inode in the same parent share
        /// a single tree item, because the key only carries the inode and the parent.
        /// </summary>
        private static void AddInodeRef(Dictionary<(ulong Ino, ulong Parent), List<byte>> Refs,
            ulong Ino, ulong Parent, int Index, string Name)
        {
            if (!Refs.TryGetValue((Ino, Parent), out var Value))
            {
                Value = new List<byte>();
                Refs[(Ino, Parent)] = Value;
            }

            Value.AddRange(InodeRef(Index, Name));
        }

        private void CompressChunk(byte[] Input, out byte Compression, out byte[] Stored,
            out ulong DiskLength)
        {
            Compression = 0;
            Stored = null;
            DiskLength = (ulong)Input.Length;

            if (CompressionMode == BtrfsCompression.None)
                return;

            byte[] Packed;
            try
            {
                Packed = CompressionMode switch
                {
                    BtrfsCompression.Zlib => CompressZlib(Input),
                    BtrfsCompression.Zstd => CompressZstd(Input),
                    BtrfsCompression.Lzo => CompressLzo(Input),
                    _ => null
                };
            }
            catch (Exception)
            {
                return;
            }

            if ((Packed == null) || (Packed.Length >= Input.Length))
                return;

            DiskLength = Align((ulong)Packed.Length);
            Stored = new byte[DiskLength];
            Array.Copy(Packed, Stored, Packed.Length);
            Compression = (byte)CompressionMode;
        }

        private static byte[] CompressZlib(byte[] Input)
        {
            using var Output = new MemoryStream();
            using (var Zlib = new ZLibStream(Output, CompressionLevel.Optimal, true))
                Zlib.Write(Input, 0, Input.Length);
            return Output.ToArray();
        }

        private static byte[] CompressZstd(byte[] Input)
        {
            using var Compressor = new ZstdSharp.Compressor();
            return Compressor.Wrap(Input).ToArray();
        }

        private static byte[] CompressLzo(byte[] Input)
        {
            using var Output = new MemoryStream();
            Output.Write(new byte[4], 0, 4);
            for (int Offset = 0; Offset < Input.Length; Offset += SectorSize)
            {
                int Length = Math.Min(SectorSize, Input.Length - Offset);
                var Block = new byte[Length];
                Array.Copy(Input, Offset, Block, 0, Length);
                var Packed = NyaLZO.LZO1xCompressor.Compress(Block);

                long Remaining = SectorSize - (Output.Position % SectorSize);
                if (Remaining < 4)
                    Output.Write(new byte[Remaining], 0, (int)Remaining);

                var Size = new byte[4];
                Size[0] = (byte)Packed.Length;
                Size[1] = (byte)(Packed.Length >> 8);
                Size[2] = (byte)(Packed.Length >> 16);
                Size[3] = (byte)(Packed.Length >> 24);
                Output.Write(Size, 0, 4);
                Output.Write(Packed, 0, Packed.Length);
            }

            var Result = Output.ToArray();
            int Total = Result.Length;
            Result[0] = (byte)Total;
            Result[1] = (byte)(Total >> 8);
            Result[2] = (byte)(Total >> 16);
            Result[3] = (byte)(Total >> 24);
            return Result;
        }

        private static byte[] ChecksumsOf(byte[] Data)
        {
            int Sectors = Data.Length / SectorSize;
            var Result = new byte[Sectors * 4];
            for (int I = 0; I < Sectors; I++)
            {
                uint Crc = BtrfsTreeReader.Crc32c(Data, I * SectorSize, SectorSize);
                Result[I * 4] = (byte)Crc;
                Result[I * 4 + 1] = (byte)(Crc >> 8);
                Result[I * 4 + 2] = (byte)(Crc >> 16);
                Result[I * 4 + 3] = (byte)(Crc >> 24);
            }
            return Result;
        }

        private static ulong Align(ulong Value) => (Value + (ulong)SectorSize - 1) /
            (ulong)SectorSize * (ulong)SectorSize;

        private static bool IsSuperblockLocation(ulong Address) =>
            ((Address >= SuperblockMirror1) && (Address < SuperblockMirror1 + SuperblockSize)) ||
            ((Address >= SuperblockMirror2) && (Address < SuperblockMirror2 + SuperblockSize));

        private static ulong SkipReserved(ulong Address)
        {
            while (IsSuperblockLocation(Address))
                Address += SuperblockSize;
            return Address;
        }

        private static ulong NextReservedStart(ulong Address)
        {
            if (Address <= SuperblockMirror1)
                return SuperblockMirror1;
            if (Address <= SuperblockMirror2)
                return SuperblockMirror2;
            return ulong.MaxValue;
        }

        private static byte FileTypeOf(FilesystemItemType Type) => Type switch
        {
            FilesystemItemType.Directory => BtrfsFormat.FtDir,
            FilesystemItemType.SymLink => BtrfsFormat.FtSymlink,
            FilesystemItemType.Character => BtrfsFormat.FtChar,
            FilesystemItemType.Block => BtrfsFormat.FtBlock,
            FilesystemItemType.Fifo => BtrfsFormat.FtFifo,
            FilesystemItemType.Socket => BtrfsFormat.FtSocket,
            _ => BtrfsFormat.FtFile
        };

        private static uint ModeOf(FsNode Node)
        {
            uint Type = Node.Type switch
            {
                FilesystemItemType.Directory => 0x4000,
                FilesystemItemType.SymLink => 0xA000,
                FilesystemItemType.Character => 0x2000,
                FilesystemItemType.Block => 0x6000,
                FilesystemItemType.Fifo => 0x1000,
                FilesystemItemType.Socket => 0xC000,
                _ => 0x8000
            };
            return Type | (Node.Mode & 0xFFF);
        }

        private static byte[] InodeItem(ulong Size, ulong Nbytes, uint Mode, uint User,
            uint Group, ulong RDev, uint Flags, DateTime Created, DateTime Modified,
            uint NLink = 1, ulong GenerationOverride = Generation)
        {
            var Data = new byte[160];
            WriteU64(Data, 0, GenerationOverride);
            WriteU64(Data, 16, Size);
            WriteU64(Data, 24, Nbytes);
            WriteU32(Data, 40, NLink);
            WriteU32(Data, 44, User);
            WriteU32(Data, 48, Group);
            WriteU32(Data, 52, Mode);
            WriteU64(Data, 56, RDev);
            WriteU64(Data, 64, Flags);

            if (NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(Modified))
            {
                long M = NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(Modified);
                WriteTime(Data, 112, M);   // atime
                WriteTime(Data, 124, M);   // mtime
                WriteTime(Data, 136, M);   // ctime
            }
            if (NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(Created))
                WriteTime(Data, 148, NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(Created)); // otime

            return Data;
        }

        private static void WriteTime(byte[] Data, int Offset, long Seconds) =>
            WriteU64(Data, Offset, (ulong)Seconds);

        private static byte[] InodeRef(int Index, string Name)
        {
            var Bytes = Encoding.UTF8.GetBytes(Name);
            var Data = new byte[10 + Bytes.Length];
            WriteU64(Data, 0, (ulong)Index);
            WriteU16(Data, 8, (ushort)Bytes.Length);
            Array.Copy(Bytes, 0, Data, 10, Bytes.Length);
            return Data;
        }

        private static void AddXattrItems(List<BuildItem> Items, ulong Ino,
            Dictionary<string, byte[]> Xattrs)
        {
            if ((Xattrs == null) || (Xattrs.Count == 0))
                return;

            foreach (var X in Xattrs)
            {
                var Name = Encoding.UTF8.GetBytes(X.Key);
                var Value = X.Value ?? Array.Empty<byte>();
                var Data = new byte[30 + Name.Length + Value.Length];
                WriteU64(Data, 17, Generation);
                WriteU16(Data, 25, (ushort)Value.Length);
                WriteU16(Data, 27, (ushort)Name.Length);
                Data[29] = 8; // BTRFS_FT_XATTR
                Array.Copy(Name, 0, Data, 30, Name.Length);
                Array.Copy(Value, 0, Data, 30 + Name.Length, Value.Length);
                Items.Add(new BuildItem(Ino, BtrfsFormat.KeyXattrItem, NameHash(X.Key), Data));
            }
        }

        private static byte[] DirValue(ulong Ino, byte LocationType, ulong LocationOffset,
            string Name, byte FileType)
        {
            var Bytes = Encoding.UTF8.GetBytes(Name);
            var Data = new byte[30 + Bytes.Length];
            WriteU64(Data, 0, Ino);
            Data[8] = LocationType;
            WriteU64(Data, 9, LocationOffset);
            WriteU64(Data, 17, Generation);
            WriteU16(Data, 25, 0);
            WriteU16(Data, 27, (ushort)Bytes.Length);
            Data[29] = FileType;
            Array.Copy(Bytes, 0, Data, 30, Bytes.Length);
            return Data;
        }

        private static byte[] InlineExtent(byte[] Content)
        {
            var Data = new byte[21 + Content.Length];
            WriteU64(Data, 0, Generation);
            WriteU64(Data, 8, (ulong)Content.Length);
            Data[20] = BtrfsFormat.ExtentInline;
            Array.Copy(Content, 0, Data, 21, Content.Length);
            return Data;
        }

        private static byte[] RegularExtent(ulong Disk, ulong DiskLength, ulong RamBytes,
            byte Compression)
        {
            var Data = new byte[53];
            WriteU64(Data, 0, Generation);
            WriteU64(Data, 8, RamBytes);
            Data[16] = Compression;
            Data[20] = BtrfsFormat.ExtentReg;
            WriteU64(Data, 21, Disk);
            WriteU64(Data, 29, DiskLength);
            WriteU64(Data, 37, 0);
            WriteU64(Data, 45, RamBytes);
            return Data;
        }

        private static byte[] RootItem(ulong Bytenr, byte Level, ulong BytesUsed,
            ulong RootDirId, byte[] Uuid)
        {
            var Data = new byte[439];
            WriteU64(Data, 160, Generation);
            WriteU64(Data, 168, RootDirId);
            WriteU64(Data, 176, Bytenr);
            WriteU64(Data, 192, BytesUsed);
            WriteU32(Data, 216, 1);
            Data[238] = Level;
            WriteU64(Data, 239, Generation);
            if (Uuid != null)
                Array.Copy(Uuid, 0, Data, 247, Math.Min(16, Uuid.Length));
            return Data;
        }

        private byte[] ChunkItem(ulong Start, ulong Length, ulong Type,
            uint Io, ushort SubStripes)
        {
            var Data = new byte[80];
            WriteU64(Data, 0, Length);
            WriteU64(Data, 8, 2);
            WriteU64(Data, 16, 65536);
            WriteU64(Data, 24, Type);
            WriteU32(Data, 32, Io);
            WriteU32(Data, 36, Io);
            WriteU32(Data, 40, SectorSize);
            WriteU16(Data, 44, 1);
            WriteU16(Data, 46, SubStripes);
            WriteU64(Data, 48, 1);
            WriteU64(Data, 56, Start);
            Array.Copy(DeviceId, 0, Data, 64, 16);
            return Data;
        }

        private byte[] DevItem(ulong Total, ulong BytesUsed)
        {
            var Data = new byte[98];
            WriteU64(Data, 0, 1);
            WriteU64(Data, 8, Total);
            WriteU64(Data, 16, BytesUsed);
            WriteU32(Data, 24, SectorSize);
            WriteU32(Data, 28, SectorSize);
            WriteU32(Data, 32, SectorSize);
            Array.Copy(DeviceId, 0, Data, 66, 16);
            Array.Copy(FsId, 0, Data, 82, 16);
            return Data;
        }

        private byte[] DevExtent(ulong ChunkOffset, ulong Length)
        {
            var Data = new byte[48];
            WriteU64(Data, 0, BtrfsFormat.ChunkTreeObjectid);
            WriteU64(Data, 8, BtrfsFormat.FirstChunkTreeObjectid);
            WriteU64(Data, 16, ChunkOffset);
            WriteU64(Data, 24, Length);
            Array.Copy(ChunkId, 0, Data, 32, 16);
            return Data;
        }

        private static ulong NameHash(string Name)
        {
            var Bytes = Encoding.UTF8.GetBytes(Name);
            return BtrfsTreeReader.Crc32cRaw(0xFFFFFFFEu, Bytes, 0, Bytes.Length);
        }

        private static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteU64(byte[] Data, int Offset, ulong Value)
        {
            for (int I = 0; I < 8; I++)
                Data[Offset + I] = (byte)(Value >> (I * 8));
        }

        private static ulong ReadU64(byte[] Data, int Offset) => BtrfsFormat.U64(Data, Offset);

        private static byte[] PutU64(ulong Value)
        {
            var Data = new byte[8];
            WriteU64(Data, 0, Value);
            return Data;
        }

        private readonly byte[] FsId = NewUuid();
        private readonly byte[] DeviceId = NewUuid();
        private readonly byte[] ChunkId = NewUuid();

        private static byte[] NewUuid()
        {
            var Text = Guid.NewGuid().ToString("N");
            var Data = new byte[16];
            for (int I = 0; I < 16; I++)
                Data[I] = Convert.ToByte(Text.Substring(I * 2, 2), 16);
            return Data;
        }

        /// <summary>In-memory image and tree packer.</summary>
        private sealed class ImageWriter
        {
            public readonly byte[] Data;
            private readonly int NodeSize;
            public readonly byte[] FsId;
            public readonly byte[] ChunkId;
            public readonly List<BlockInfo> Blocks = new();

            public ulong Cursor;

            public ImageWriter(int Size, int NodeSize, byte[] FsId, byte[] ChunkId)
            {
                Data = new byte[Size];
                this.NodeSize = NodeSize;
                this.FsId = FsId;
                this.ChunkId = ChunkId;
            }

            public List<BlockInfo> BlocksOf(ulong Owner)
            {
                var Result = new List<BlockInfo>();
                foreach (var Block in Blocks)
                    if (Block.Owner == Owner)
                        Result.Add(Block);
                return Result;
            }

            public int LastLevel(ulong Owner)
            {
                int Level = 0;
                foreach (var Block in Blocks)
                    if ((Block.Owner == Owner) && (Block.Level > Level))
                        Level = Block.Level;
                return Level;
            }

            public void Reset(ulong Cursor)
            {
                this.Cursor = Cursor;
            }

            public void KeepOnly(params ulong[] Owners)
            {
                var Allowed = new HashSet<ulong>(Owners);
                Blocks.RemoveAll(B => !Allowed.Contains(B.Owner));
            }

            public ulong Allocate()
            {
                ulong Address = SkipReserved(Cursor);
                if (Address + (ulong)NodeSize > (ulong)Data.LongLength)
                    throw new NoSpaceException("Btrfs image is too small for the metadata");
                Cursor = Address + (ulong)NodeSize;
                return Address;
            }

            public ulong Pack(List<BuildItem> Items, ulong Owner)
            {
                Items.Sort((A, B) =>
                {
                    int C = A.ObjectId.CompareTo(B.ObjectId);
                    if (C != 0) return C;
                    C = A.Type.CompareTo(B.Type);
                    if (C != 0) return C;
                    return A.Offset.CompareTo(B.Offset);
                });

                var Leaves = new List<List<BuildItem>>();
                var Current = new List<BuildItem>();
                int Used = 0;
                foreach (var Item in Items)
                {
                    int Need = 25 + Item.Data.Length;
                    if ((Current.Count > 0) &&
                        (BtrfsFormat.HeaderSize + Used + Need > NodeSize))
                    {
                        Leaves.Add(Current);
                        Current = new List<BuildItem>();
                        Used = 0;
                    }
                    Current.Add(Item);
                    Used += Need;
                }
                if (Current.Count > 0)
                    Leaves.Add(Current);
                if (Leaves.Count == 0)
                    Leaves.Add(new List<BuildItem>());

                var Nodes = new List<(ulong Obj, byte Type, ulong Off, ulong Address)>();
                foreach (var Leaf in Leaves)
                {
                    ulong Address = Allocate();
                    WriteLeaf(Address, Owner, Leaf);
                    Blocks.Add(new BlockInfo { Address = Address, Level = 0, Owner = Owner });
                    var First = Leaf.Count > 0
                        ? (Leaf[0].ObjectId, Leaf[0].Type, Leaf[0].Offset)
                        : (0UL, (byte)0, 0UL);
                    Nodes.Add((First.Item1, First.Item2, First.Item3, Address));
                }

                int ChildLevel = 1;
                while (Nodes.Count > 1)
                {
                    var Parents = new List<(ulong, byte, ulong, ulong)>();
                    for (int I = 0; I < Nodes.Count; I += 255)
                    {
                        ulong Address = Allocate();
                        WriteNode(Address, Owner, (byte)ChildLevel,
                            Nodes.GetRange(I, Math.Min(255, Nodes.Count - I)));
                        Blocks.Add(new BlockInfo { Address = Address, Level = (byte)ChildLevel, Owner = Owner });
                        Parents.Add((Nodes[I].Obj, Nodes[I].Type, Nodes[I].Off, Address));
                    }
                    Nodes = Parents;
                    ChildLevel++;
                }

                return Nodes[0].Address;
            }

            private void WriteLeaf(ulong Address, ulong Owner, List<BuildItem> Items)
            {
                var Raw = new byte[NodeSize];
                WriteHeader(Raw, Address, Owner, 0, Items.Count);
                int TableEnd = BtrfsFormat.HeaderSize + Items.Count * 25;
                int Position = NodeSize;
                for (int I = 0; I < Items.Count; I++)
                {
                    var Item = Items[I];
                    Position -= Item.Data.Length;
                    if (Position < TableEnd)
                        throw new NoSpaceException("Btrfs leaf overflow");
                    Array.Copy(Item.Data, 0, Raw, Position, Item.Data.Length);
                    int P = BtrfsFormat.HeaderSize + I * 25;
                    Raw[P] = (byte)Item.ObjectId;
                    Raw[P + 1] = (byte)(Item.ObjectId >> 8);
                    Raw[P + 2] = (byte)(Item.ObjectId >> 16);
                    Raw[P + 3] = (byte)(Item.ObjectId >> 24);
                    Raw[P + 4] = (byte)(Item.ObjectId >> 32);
                    Raw[P + 5] = (byte)(Item.ObjectId >> 40);
                    Raw[P + 6] = (byte)(Item.ObjectId >> 48);
                    Raw[P + 7] = (byte)(Item.ObjectId >> 56);
                    Raw[P + 8] = Item.Type;
                    for (int J = 0; J < 8; J++)
                        Raw[P + 9 + J] = (byte)(Item.Offset >> (J * 8));
                    WriteU32(Raw, P + 17, (uint)(Position - BtrfsFormat.HeaderSize));
                    WriteU32(Raw, P + 21, (uint)Item.Data.Length);
                }
                FinishBlock(Raw, Address);
            }

            private void WriteNode(ulong Address, ulong Owner, byte Level,
                List<(ulong Obj, byte Type, ulong Off, ulong Address)> Children)
            {
                var Raw = new byte[NodeSize];
                WriteHeader(Raw, Address, Owner, Level, Children.Count);
                for (int I = 0; I < Children.Count; I++)
                {
                    var Child = Children[I];
                    int P = BtrfsFormat.HeaderSize + I * 33;
                    WriteU64(Raw, P, Child.Obj);
                    Raw[P + 8] = Child.Type;
                    WriteU64(Raw, P + 9, Child.Off);
                    WriteU64(Raw, P + 17, Child.Address);
                    WriteU64(Raw, P + 25, Generation);
                }
                FinishBlock(Raw, Address);
            }

            private void WriteHeader(byte[] Raw, ulong Address, ulong Owner, byte Level,
                int Count)
            {
                Array.Copy(FsId, 0, Raw, 32, 16);
                WriteU64(Raw, 48, Address);
                WriteU64(Raw, 56, 1UL | (1UL << 56));
                Array.Copy(ChunkId, 0, Raw, 64, 16);
                WriteU64(Raw, 80, Generation);
                WriteU64(Raw, 88, Owner);
                WriteU32(Raw, 96, (uint)Count);
                Raw[100] = Level;
            }

            private void FinishBlock(byte[] Raw, ulong Address)
            {
                WriteU32(Raw, 0, BtrfsTreeReader.Crc32c(Raw, 32, Raw.Length - 32));
                Array.Copy(Raw, 0, Data, (long)Address, Raw.Length);
            }

            public void WriteSuperblock(ulong Offset, ulong Root, byte RootLevel,
                ulong ChunkRoot, byte ChunkRootLevel, ulong TotalBytes, ulong BytesUsed,
                string Label, byte[] FsIdBytes, byte[] DevItemBytes,
                byte[] SystemChunkItem)
            {
                var Sb = new byte[4096];
                Array.Copy(FsIdBytes, 0, Sb, 32, 16);
                WriteU64(Sb, 48, Offset);
                WriteU64(Sb, 56, 1);
                WriteU64(Sb, 64, 0x4D5F53665248425F);
                WriteU64(Sb, 72, Generation);
                WriteU64(Sb, 80, Root);
                WriteU64(Sb, 88, ChunkRoot);
                WriteU64(Sb, 112, TotalBytes);
                WriteU64(Sb, 120, BytesUsed);
                WriteU64(Sb, 128, BtrfsFormat.RootTreeDirObjectid);
                WriteU64(Sb, 136, 1);
                WriteU32(Sb, 144, SectorSize);
                WriteU32(Sb, 148, (uint)NodeSize);
                WriteU32(Sb, 152, (uint)NodeSize);
                WriteU32(Sb, 156, SectorSize);

                var SysEntry = new byte[17 + SystemChunkItem.Length];
                WriteU64(SysEntry, 0, BtrfsFormat.FirstChunkTreeObjectid);
                SysEntry[8] = BtrfsFormat.KeyChunkItem;
                WriteU64(SysEntry, 9, SystemStart);
                Array.Copy(SystemChunkItem, 0, SysEntry, 17, SystemChunkItem.Length);

                WriteU32(Sb, 160, (uint)SysEntry.Length);
                WriteU64(Sb, 164, Generation);
                WriteU64(Sb, 188, BtrfsFormat.IncompatMixedBackref |
                    BtrfsFormat.IncompatMixedGroups | BtrfsFormat.IncompatExtendedIref |
                    BtrfsFormat.IncompatSkinnyMetadata | BtrfsFormat.IncompatNoHoles);
                WriteU16(Sb, 196, 0);
                Sb[198] = RootLevel;
                Sb[199] = ChunkRootLevel;
                Sb[200] = 0;

                Array.Copy(DevItemBytes, 0, Sb, 201, 98);
                var LabelBytes = Encoding.UTF8.GetBytes(Label ?? "");
                Array.Copy(LabelBytes, 0, Sb, 299, Math.Min(255, LabelBytes.Length));
                Array.Copy(SysEntry, 0, Sb, 811, SysEntry.Length);

                WriteU32(Sb, 0, BtrfsTreeReader.Crc32c(Sb, 32, Sb.Length - 32));
                Array.Copy(Sb, 0, Data, (long)Offset, Sb.Length);

                foreach (ulong Mirror in new[] { SuperblockMirror1, SuperblockMirror2 })
                {
                    if ((Mirror == Offset) || (Mirror + SuperblockSize > (ulong)Data.LongLength))
                        continue;
                    WriteU64(Sb, 48, Mirror);
                    WriteU32(Sb, 0, BtrfsTreeReader.Crc32c(Sb, 32, Sb.Length - 32));
                    Array.Copy(Sb, 0, Data, (long)Mirror, Sb.Length);
                }
            }
        }
    }
}
