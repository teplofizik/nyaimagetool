using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Read-only reader for VMware VMFS6 (format 6.82) datastores: GPT or
    /// bare VMFS partition, LVM6 single-device volume, filesystem descriptor,
    /// resource files (.fdc/.sbc/.pbc/.pb2), file block maps, directories and
    /// symbolic links.  Raw device mappings and VMFS-L are not supported.
    /// </summary>
    public sealed class Vmfs6Reader : IFilesystemReader, IReadCompleteness, IRootFsInfo, IDirectoryIdentity
    {
        private enum SysFile { FileDescriptors, SubBlocks, PointerBlocks, PointerBlocks2 }

        private sealed class NeedsResourceException : Exception
        {
            public readonly SysFile Needed;
            public NeedsResourceException(SysFile Needed) : base("VMFS6: needs " + Needed) => this.Needed = Needed;
        }

        private sealed class LvmRun
        {
            public long Logical;
            public long Physical;
            public long Length;
        }

        private sealed class Extent
        {
            public long Offset;
            public long Length;
            public int Kind; // 0 data, 1 to-be-zeroed, 2 hole
            public long VolumeOffset;
        }

        private sealed class BlockMap
        {
            public long Length;
            public readonly List<Extent> Extents = new List<Extent>();

            private Extent FindExtent(long Offset)
            {
                for (int I = 0; I < Extents.Count; I++)
                {
                    Extent E = Extents[I];
                    if (Offset >= E.Offset && Offset < E.Offset + E.Length)
                        return E;
                }
                return null;
            }

            public void ReadInto(Vmfs6Reader Owner, long Offset, byte[] Buffer, int BufferOffset, int Count, bool DataOnly)
            {
                if (Offset < 0 || Count < 0 || Offset + Count > Length)
                    throw new InvalidOperationException("VMFS6: read beyond file end");
                int Done = 0;
                while (Done < Count)
                {
                    Extent E = FindExtent(Offset);
                    if (E == null)
                        throw new InvalidOperationException("VMFS6: file offset is not covered by the block map");
                    long Within = Offset - E.Offset;
                    int Take = (int)Math.Min(E.Length - Within, Count - Done);
                    if (E.Kind == 0)
                    {
                        Owner.VolumeReadInto(E.VolumeOffset + Within, Buffer, BufferOffset + Done, Take);
                    }
                    else if (DataOnly)
                    {
                        throw new InvalidOperationException("VMFS6: metadata lies in an unallocated or to-be-zeroed block");
                    }
                    else
                    {
                        Array.Clear(Buffer, BufferOffset + Done, Take);
                    }
                    Done += Take;
                    Offset += Take;
                }
            }

            public long Locate(long Offset, long Length)
            {
                if (Offset < 0 || Length < 0 || Offset + Length > this.Length)
                    throw new InvalidOperationException("VMFS6: metadata locate beyond file end");
                Extent E = FindExtent(Offset);
                if (E == null)
                    throw new InvalidOperationException("VMFS6: metadata offset is not covered by the block map");
                long Within = Offset - E.Offset;
                if (E.Kind != 0 || E.Length - Within < Length)
                    throw new InvalidOperationException("VMFS6: metadata is not backed by one contiguous allocated extent");
                return E.VolumeOffset + Within;
            }
        }

        private sealed class Inode
        {
            public Vmfs6FdAddr Addr;
            public long VolumeOffset;
            public uint Kind;
            public bool IsDir;
            public uint Generation;
            public uint LinkCount;
            public long Length;
            public long BlockSize;
            public long BlockCount;
            public uint MTime, CTime, ATime;
            public uint Uid, Gid, Mode;
            public uint Addressing;
            public long UnwrittenBlocks;
            public byte BlockShift;
            public uint LockMode;
            public Vmfs6Uuid LockOwner;
            public ulong[] Addrs;
        }

        private sealed class ResourceFile
        {
            public SysFile Which;
            public string Name;
            public BlockMap Map;
            public Vmfs6ResourceHeader Header;

            public long Locate(Vmfs6Reader Owner, long Cluster, long Resource)
            {
                long Off = Header.ResourceOffset(Cluster, Resource, Name);
                return Map.Locate(Off, Header.ResourceSize);
            }
        }

        private sealed class DirEntry
        {
            public string Name;
            public Vmfs6FdAddr Addr;
            public uint Kind;
        }

        private readonly IRandomAccessStore Store;
        private readonly long ImageLength;
        private long PartitionStart;
        private long PartitionLength;
        private readonly List<LvmRun> Runs = new List<LvmRun>();
        private long VolumeLength;
        private string LvmVolumeName = "";
        private Vmfs6Uuid LvmVolumeUuid;
        private uint LvmSnapId;

        private long MetadataBlockSize = Vmfs6Format.MetadataBlockSize;
        private long DescriptorSize = Vmfs6Format.DescriptorSize;
        private long MetadataOffset = Vmfs6Format.MetadataBlockSize;
        private long ResidentOffset = Vmfs6Format.ResidentOffset;
        private long ResidentCapacity = Vmfs6Format.ResidentCapacity;
        private long AddressArrayOffset = Vmfs6Format.AddressArrayOffset;
        private long FdAddrCount = Vmfs6Format.AddressArrayCount;
        private long FileBlockSize = Vmfs6Format.FileBlockSize;
        private long SubBlockSize = Vmfs6Format.SubBlockSize;
        private int LfbShift = Vmfs6Format.LfbShift;
        private long SfbPerCluster = Vmfs6Format.SfbPerCluster;
        private long PointersPerBlock = Vmfs6Format.PointersPerBlock;
        private long PointerBlockSize = Vmfs6Format.PointerBlockSize;
        private long SystemDescriptorsOffset;

        private readonly Dictionary<SysFile, ResourceFile> Resources = new Dictionary<SysFile, ResourceFile>();
        private readonly Dictionary<uint, Inode> InodeCache = new Dictionary<uint, Inode>();
        private readonly Dictionary<uint, BlockMap> MapCache = new Dictionary<uint, BlockMap>();
        private readonly Dictionary<uint, List<DirEntry>> DirCache = new Dictionary<uint, List<DirEntry>>();
        private Inode Root;
        private bool Complete = true;

        public bool IsComplete => Complete;
        public long VolumeBytes => VolumeLength;
        public string Label { get; private set; }
        public string Uuid { get; private set; }
        public string Version { get; private set; }
        public long Capacity => VolumeLength;
        public long FileBlockSizeBytes => FileBlockSize;
        public uint ActiveHeartbeats { get; private set; }
        public long PartitionOffset => PartitionStart;

        public Vmfs6Reader(byte[] Data) : this(Data != null ? new ImageData(Data) : throw new InvalidOperationException("VMFS6: no image data"))
        {
        }

        public Vmfs6Reader(ImageData Data)
        {
            if (Data == null)
                throw new InvalidOperationException("VMFS6: no image data");
            Store = Data.ToStore();
            ImageLength = Store.Length;
            Open();
        }

        private Vmfs6Reader(IRandomAccessStore Store)
        {
            this.Store = Store ?? throw new InvalidOperationException("VMFS6: no image data");
            ImageLength = Store.Length;
            Open();
        }

        private byte[] ReadAt(long Offset, int Count)
        {
            if (Offset < 0 || Count < 0 || Offset > ImageLength || Count > ImageLength - Offset)
                throw new InvalidOperationException("VMFS6: read outside image");
            byte[] B = new byte[Count];
            try
            {
                Store.Read(Offset, B, 0, Count);
            }
            catch (Exception E)
            {
                throw new InvalidOperationException("VMFS6: storage read failed: " + E.Message);
            }
            return B;
        }

        private byte[] PartitionRead(long Offset, int Count)
        {
            if (Offset < 0 || Count < 0 || Offset > PartitionLength || Count > PartitionLength - Offset)
                throw new InvalidOperationException("VMFS6: read outside VMFS partition");
            return ReadAt(PartitionStart + Offset, Count);
        }

        private byte[] VolumeRead(long Offset, int Count)
        {
            if (Offset < 0 || Count < 0 || Offset > VolumeLength || Count > VolumeLength - Offset)
                throw new InvalidOperationException("VMFS6: read outside logical volume");
            byte[] B = new byte[Count];
            VolumeReadInto(Offset, B, 0, Count);
            return B;
        }

        private void VolumeReadInto(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (Offset < 0 || Count < 0 || Offset > VolumeLength || Count > VolumeLength - Offset)
                throw new InvalidOperationException("VMFS6: read outside logical volume");
            int Done = 0;
            while (Done < Count)
            {
                LvmRun Run = null;
                for (int I = 0; I < Runs.Count; I++)
                {
                    LvmRun R = Runs[I];
                    if (Offset >= R.Logical && Offset < R.Logical + R.Length)
                    {
                        Run = R;
                        break;
                    }
                }
                if (Run == null)
                    throw new InvalidOperationException("VMFS6: volume offset is not covered by LVM extents");
                long Within = Offset - Run.Logical;
                int Take = (int)Math.Min(Run.Length - Within, Count - Done);
                byte[] Tmp = PartitionRead(Run.Physical + Within, Take);
                System.Buffer.BlockCopy(Tmp, 0, Buffer, BufferOffset + Done, Take);
                Done += Take;
                Offset += Take;
            }
        }

        private bool ProbeLvm(long PartitionStartOffset)
        {
            if (PartitionStartOffset < 0 || PartitionStartOffset + Vmfs6Format.LvmDeviceHeaderOffset + 4 > ImageLength)
                return false;
            byte[] M = ReadAt(PartitionStartOffset + Vmfs6Format.LvmDeviceHeaderOffset, 4);
            return Vmfs6Format.ReadU32(M, 0) == Vmfs6Format.LvmMagic;
        }

        private static bool ParseGpt(IRandomAccessStore Store, long ImageLength, int SectorSize, out List<KeyValuePair<long, long>> VmfsPartitions)
        {
            VmfsPartitions = null;
            if (ImageLength < (long)SectorSize * 3)
                return false;
            byte[] Header = new byte[SectorSize];
            try { Store.Read(SectorSize, Header, 0, SectorSize); }
            catch { return false; }
            if (Encoding.ASCII.GetString(Header, 0, 8) != "EFI PART")
                return false;
            uint HeaderSize = Vmfs6Format.ReadU32(Header, 12);
            if (HeaderSize < 92 || HeaderSize > (uint)SectorSize)
                return false;
            uint StoredCrc = Vmfs6Format.ReadU32(Header, 16);
            byte[] Copy = new byte[HeaderSize];
            Buffer.BlockCopy(Header, 0, Copy, 0, (int)HeaderSize);
            Copy[16] = Copy[17] = Copy[18] = Copy[19] = 0;
            if (Vmfs6Format.Crc32(Copy, 0, Copy.Length) != StoredCrc)
                return false;
            ulong EntriesLba = Vmfs6Format.ReadU64(Header, 72);
            uint EntryCount = Vmfs6Format.ReadU32(Header, 80);
            uint EntrySize = Vmfs6Format.ReadU32(Header, 84);
            if (EntryCount == 0 || EntryCount > 1024 || EntrySize < 128 || EntrySize > 4096)
                return false;
            long TableOffset;
            long TableLen;
            try
            {
                TableOffset = checked((long)EntriesLba * SectorSize);
                TableLen = checked((long)EntryCount * EntrySize);
            }
            catch { return false; }
            if (TableOffset < 0 || TableLen <= 0 || TableOffset + TableLen > ImageLength)
                return false;
            byte[] Table = new byte[(int)TableLen];
            try { Store.Read(TableOffset, Table, 0, (int)TableLen); }
            catch { return false; }
            if (Vmfs6Format.Crc32(Table, 0, Table.Length) != Vmfs6Format.ReadU32(Header, 88))
                return false;
            VmfsPartitions = new List<KeyValuePair<long, long>>();
            for (int I = 0; I < EntryCount; I++)
            {
                int E = (int)(I * EntrySize);
                bool ZeroGuid = true;
                for (int J = 0; J < 16; J++)
                    if (Table[E + J] != 0) { ZeroGuid = false; break; }
                if (ZeroGuid)
                    continue;
                if (!Vmfs6Format.IsValidGuid(Table, E, Vmfs6Format.VmfsPartitionTypeGuid))
                    continue;
                ulong FirstLba = Vmfs6Format.ReadU64(Table, E + 32);
                ulong LastLba = Vmfs6Format.ReadU64(Table, E + 40);
                if (LastLba < FirstLba)
                    continue;
                long Start, Len;
                try
                {
                    Start = checked((long)FirstLba * SectorSize);
                    long Sectors = checked((long)(LastLba - FirstLba) + 1);
                    Len = checked(Sectors * SectorSize);
                }
                catch { continue; }
                if (Start < 0 || Len <= 0 || Start + Len > ImageLength)
                    continue;
                VmfsPartitions.Add(new KeyValuePair<long, long>(Start, Len));
            }
            return true;
        }

        private void FindPartition()
        {
            if (ProbeLvm(0))
            {
                PartitionStart = 0;
                PartitionLength = ImageLength;
                return;
            }
            foreach (int Sector in new[] { 512, 4096 })
            {
                if (!ParseGpt(Store, ImageLength, Sector, out var Parts))
                    continue;
                if (Parts.Count == 0)
                    throw new InvalidOperationException("VMFS6: no VMFS partition found in GPT");
                if (Parts.Count > 1)
                    throw new InvalidOperationException("VMFS6: multiple VMFS partitions found; open the VMFS partition directly");
                PartitionStart = Parts[0].Key;
                PartitionLength = Parts[0].Value;
                if (!ProbeLvm(PartitionStart))
                    throw new InvalidOperationException("VMFS6: GPT VMFS partition has no LVM header");
                return;
            }
            throw new InvalidOperationException("VMFS6: no LVM VMFS6 header or GPT partition found");
        }

        private void OpenLvm()
        {
            byte[] H = PartitionRead(Vmfs6Format.LvmDeviceHeaderOffset, Vmfs6Format.LvmDeviceHeaderSize);
            if (Vmfs6Format.ReadU32(H, 0x00) != Vmfs6Format.LvmMagic)
                throw new InvalidOperationException("VMFS6: bad LVM magic");
            uint Major = Vmfs6Format.ReadU32(H, 0x04);
            if (Major != 6)
                throw new InvalidOperationException("VMFS6: unsupported LVM major version " + Major);
            uint Align = Vmfs6Format.ReadU32(H, 0xCA);
            if (Align != 4096)
                throw new InvalidOperationException("VMFS6: unsupported LVM metadata alignment " + Align);
            uint Flags = Vmfs6Format.ReadU32(H, 0xD2);
            if (Flags != 0)
                throw new InvalidOperationException("VMFS6: unsupported LVM device flags 0x" + Flags.ToString("x"));
            uint VolumeCount = Vmfs6Format.ReadU32(H, 0x66);
            if (VolumeCount != 1)
                throw new InvalidOperationException("VMFS6: LVM device holds " + VolumeCount + " volumes");
            uint ExtentEntries = Vmfs6Format.ReadU32(H, 0x6A);
            uint ExtentMapCount = Vmfs6Format.ReadU32(H, 0xBE);
            ulong NextRegion = Vmfs6Format.ReadU64(H, 0xC2);
            if (NextRegion != 0 || ExtentMapCount > 1)
                throw new InvalidOperationException("VMFS6: extended LVM metadata layout is not supported");
            if (ExtentEntries == 0 || ExtentEntries > Vmfs6Format.MaxPeEntries)
                throw new InvalidOperationException("VMFS6: invalid LVM extent table size");

            long VolOff = Vmfs6Format.LvmDeviceHeaderOffset + (long)Align;
            byte[] V = PartitionRead(VolOff, Vmfs6Format.VolumeDescriptorSize);
            uint State = Vmfs6Format.ReadU32(V, 0x10);
            if (State != Vmfs6Format.VolStateNormal)
                throw new InvalidOperationException("VMFS6: LVM volume state " + State + " is not normal");
            long LogicalSize = checked((long)Vmfs6Format.ReadU64(V, 0x00));
            LvmVolumeUuid = new Vmfs6Uuid(V, 0x54);
            LvmSnapId = Vmfs6Format.ReadU32(V, 0x64);
            uint VolumeId = Vmfs6Format.ReadU32(V, 0x70);
            ulong FirstUnit = Vmfs6Format.ReadU64(V, 0x78);
            ulong LastUnit = Vmfs6Format.ReadU64(V, 0x80);
            uint DeviceCount = Vmfs6Format.ReadU32(V, 0x90);
            if (LogicalSize <= 0)
                throw new InvalidOperationException("VMFS6: LVM volume has zero size");
            if (LastUnit < FirstUnit)
                throw new InvalidOperationException("VMFS6: invalid LVM volume extent units");
            if (DeviceCount != 1)
                throw new InvalidOperationException("VMFS6: multi-device datastores are not supported by this single-image reader (volume spans " + DeviceCount + " devices)");
            LvmVolumeName = Vmfs6Format.DecodeText(V, 0x14, 64);

            long VolumeArea = Vmfs6Format.VolumeAreaSectors * 512;
            long BitmapOffset = VolOff + VolumeArea;
            long BitmapSize = Math.Max(Align, 1024);
            long TableOffset = BitmapOffset + BitmapSize;
            long TableLen = checked((long)ExtentEntries * Vmfs6Format.PeEntryStride);
            byte[] Table = PartitionRead(TableOffset, (int)TableLen);
            var Raw = new List<LvmRun>();
            for (int I = 0; I < ExtentEntries; I++)
            {
                int E = I * Vmfs6Format.PeEntryStride;
                if (Table[E] == 0 || Vmfs6Format.ReadU32(Table, E + 5) != VolumeId)
                    continue;
                long Physical = checked((long)Vmfs6Format.ReadU64(Table, E + 9));
                long Logical = checked((long)Vmfs6Format.ReadU64(Table, E + 0x11));
                long Length = checked((long)Vmfs6Format.ReadU64(Table, E + 0x19));
                if (Length <= 0)
                    throw new InvalidOperationException("VMFS6: LVM extent has zero length");
                if (Physical < 0 || Length < 0 || Physical + Length > PartitionLength)
                    throw new InvalidOperationException("VMFS6: LVM extent lies outside its partition");
                Raw.Add(new LvmRun { Logical = Logical, Physical = Physical, Length = Length });
            }
            if (Raw.Count == 0)
                throw new InvalidOperationException("VMFS6: no LVM extents for the volume");
            Raw.Sort((A, B) => A.Logical.CompareTo(B.Logical));
            long Expected = 0;
            foreach (var R in Raw)
            {
                if (R.Logical != Expected)
                    throw new InvalidOperationException("VMFS6: LVM extents have a gap or overlap");
                Expected = checked(Expected + R.Length);
                if (Runs.Count > 0)
                {
                    LvmRun Last = Runs[Runs.Count - 1];
                    if (Last.Physical + Last.Length == R.Physical)
                    {
                        Last.Length += R.Length;
                        continue;
                    }
                }
                Runs.Add(new LvmRun { Logical = R.Logical, Physical = R.Physical, Length = R.Length });
            }
            if (Expected != LogicalSize)
                throw new InvalidOperationException("VMFS6: LVM extents do not cover exactly the logical volume");
            VolumeLength = LogicalSize;
        }

        private void OpenFilesystem()
        {
            byte[] D = VolumeRead(Vmfs6Format.FsDescriptorOffset, Vmfs6Format.FsDescriptorReadSize);
            uint Magic = Vmfs6Format.ReadU32(D, 0x00);
            if (Magic == Vmfs6Format.FsMagicVmfsL)
                throw new InvalidOperationException("VMFS6: VMFS-L volumes are not supported");
            if (Magic != Vmfs6Format.FsMagic)
                throw new InvalidOperationException("VMFS6: bad filesystem descriptor magic 0x" + Magic.ToString("x8"));
            uint Major = Vmfs6Format.ReadU32(D, 0x04);
            byte Minor = D[0x08];
            if (Major != Vmfs6Format.FsMajor || Minor != Vmfs6Format.FsMinorVerified)
                throw new InvalidOperationException("VMFS6: unsupported filesystem version " + Major + "." + Minor + " (only 24.82 / VMFS 6.82 is supported)");
            Uuid = new Vmfs6Uuid(D, 0x09).ToString();
            Label = Vmfs6Format.DecodeText(D, 0x1D, 128);
            Version = "6." + Minor;
            uint Config = Vmfs6Format.ReadU32(D, 0x19);
            if ((Config & 0x4) == 0)
                throw new InvalidOperationException("VMFS6: filesystem configuration lacks the verified 0x4 address-layout bit");
            uint DescriptorGroupOffset = Vmfs6Format.ReadU32(D, 0xD1);
            uint DescriptorClustersPerGroup = Vmfs6Format.ReadU32(D, 0xD5);
            long FileBlock = checked((long)Vmfs6Format.ReadU64(D, 0xA1));
            uint SectorSize = Vmfs6Format.ReadU32(D, 0x9D);
            uint SubBlock = Vmfs6Format.ReadU32(D, 0xD9);
            uint PhysicalSector = Vmfs6Format.ReadU32(D, 0x130);
            uint Alignment = Vmfs6Format.ReadU32(D, 0x134);
            ushort LargeShift = Vmfs6Format.ReadU16(D, 0x138);
            ushort PointerShift = Vmfs6Format.ReadU16(D, 0x13E);
            ushort SmallBlockBits = Vmfs6Format.ReadU16(D, 0x140);
            uint ZeroGran = Vmfs6Format.ReadU32(D, 0x144);
            if (FileBlock != Vmfs6Format.FileBlockSize || SubBlock != Vmfs6Format.SubBlockSize ||
                Alignment != Vmfs6Format.MetadataBlockSize || LargeShift != Vmfs6Format.LargeBlockShift ||
                PointerShift != 16 || SmallBlockBits != 44 ||
                SectorSize != 512 || PhysicalSector != 512 || ZeroGran != (1u << 20))
                throw new InvalidOperationException("VMFS6: unsupported filesystem geometry");
            if (DescriptorClustersPerGroup == 0)
                throw new InvalidOperationException("VMFS6: zero descriptor clusters per group");
            var LvmId = new Vmfs6Uuid(D, 0xB1);
            if (!LvmId.Equals(LvmVolumeUuid))
                throw new InvalidOperationException("VMFS6: filesystem LVM volume UUID does not match the LVM volume");

            long DescriptorFileStart = checked(MetadataBlockSize * 1024 + 0x3FFFFF) & ~0xFFFFFL;
            long ClusterGroup = checked(DescriptorFileStart + DescriptorGroupOffset);
            long Headers = checked((long)DescriptorClustersPerGroup * DescriptorSize);
            SystemDescriptorsOffset = checked(ClusterGroup + Headers);
            // 0x720000 for the verified layout.
            if (SystemDescriptorsOffset != 0x720000)
                throw new InvalidOperationException("VMFS6: unexpected system descriptor offset 0x" + SystemDescriptorsOffset.ToString("x"));
        }

        private Inode ParseInode(byte[] Raw, Vmfs6FdAddr Addr, long VolumeOffset)
        {
            if (Raw.Length != DescriptorSize)
                throw new InvalidOperationException("VMFS6: invalid descriptor size");
            uint LockType = Vmfs6Format.ReadU32(Raw, 0x00);
            if (LockType != Vmfs6Format.LockTypeFd)
                throw new InvalidOperationException("VMFS6: bad file descriptor lock type 0x" + LockType.ToString("x8"));
            ulong OwnOffset = Vmfs6Format.ReadU64(Raw, 0x04);
            if (OwnOffset != (ulong)VolumeOffset)
                throw new InvalidOperationException("VMFS6: descriptor records a different own volume offset");
            int M = (int)MetadataOffset;
            uint RecordedAddr = Vmfs6Format.ReadU32(Raw, M + 0x00);
            if (RecordedAddr != Addr.Raw)
                throw new InvalidOperationException("VMFS6: descriptor records a different own address");
            uint Signature = Vmfs6Format.ReadU32(Raw, M + 0x64);
            if (Signature != Vmfs6Format.FileMetadataSignature)
                throw new InvalidOperationException("VMFS6: bad file metadata signature 0x" + Signature.ToString("x8"));
            uint Kind = Vmfs6Format.ReadU32(Raw, M + 0x0C);
            if (Kind < 2 || Kind > 6)
                throw new InvalidOperationException("VMFS6: unknown descriptor type " + Kind);
            long Cow = (long)Vmfs6Format.ReadU32(Raw, M + 0x4C) | ((long)Vmfs6Format.ReadU32(Raw, M + 0x58) << 32);
            if (Cow != 0)
                throw new InvalidOperationException("VMFS6: copy-on-write blocks are not supported");
            uint Addressing = Vmfs6Format.ReadU32(Raw, M + 0x44);
            if (Addressing != 0 && Addressing != 1 && Addressing != 2 && Addressing != 3 &&
                Addressing != 5 && Addressing != 0x10D0 && Addressing != 0x10D1)
                throw new InvalidOperationException("VMFS6: unknown addressing mode 0x" + Addressing.ToString("x"));
            uint LockMode = Vmfs6Format.ReadU32(Raw, 0x24);
            Vmfs6Uuid Owner = new Vmfs6Uuid(Raw, 0x28);
            if (LockMode == 3 && Owner.IsZero() && Vmfs6Format.ReadU32(Raw, 0x40) > 0)
                Owner = new Vmfs6Uuid(Raw, 0x54);
            uint Mode = Vmfs6Format.ReadU32(Raw, M + 0x40);
            var I = new Inode
            {
                Addr = Addr,
                VolumeOffset = VolumeOffset,
                Kind = Kind,
                IsDir = Kind == Vmfs6Format.KindDirectory ||
                    (Kind == Vmfs6Format.KindSystem && (Mode & 0xF000u) == 0x4000u),
                Generation = Vmfs6Format.ReadU32(Raw, M + 0x04),
                LinkCount = Vmfs6Format.ReadU32(Raw, M + 0x08),
                Length = checked((long)Vmfs6Format.ReadU64(Raw, M + 0x14)),
                BlockSize = checked((long)Vmfs6Format.ReadU64(Raw, M + 0x1C)),
                BlockCount = checked((long)Vmfs6Format.ReadU64(Raw, M + 0x24)),
                MTime = Vmfs6Format.ReadU32(Raw, M + 0x2C),
                CTime = Vmfs6Format.ReadU32(Raw, M + 0x30),
                ATime = Vmfs6Format.ReadU32(Raw, M + 0x34),
                Uid = Vmfs6Format.ReadU32(Raw, M + 0x38),
                Gid = Vmfs6Format.ReadU32(Raw, M + 0x3C),
                Mode = Mode,
                Addressing = Addressing,
                UnwrittenBlocks = (long)Vmfs6Format.ReadU32(Raw, M + 0x48) | ((long)Vmfs6Format.ReadU32(Raw, M + 0x54) << 32),
                BlockShift = Raw[M + 0x89],
                LockMode = LockMode,
                LockOwner = Owner,
                Addrs = new ulong[FdAddrCount]
            };
            int AddrBase = (int)AddressArrayOffset;
            for (int J = 0; J < I.Addrs.Length; J++)
                I.Addrs[J] = Vmfs6Format.ReadU64(Raw, AddrBase + J * 8);
            if (LockMode != 0 && LockMode != 2)
                Complete = false;
            return I;
        }

        private Inode ReadInode(Vmfs6FdAddr Addr, bool AllowNull = false)
        {
            if (InodeCache.TryGetValue(Addr.Raw, out Inode Cached))
                return Cached;
            if (!Resources.TryGetValue(SysFile.FileDescriptors, out ResourceFile Fdc))
                throw new NeedsResourceException(SysFile.FileDescriptors);
            if (Fdc.Header.ResourceSize != DescriptorSize)
                throw new InvalidOperationException("VMFS6: .fdc.sf resource size does not match file descriptor size");
            long Off = Fdc.Locate(this, (long)Addr.Cluster, (long)Addr.Resource);
            byte[] Raw = VolumeRead(Off, (int)DescriptorSize);
            if (Vmfs6Format.AllZero(Raw, 0, Raw.Length))
            {
                if (AllowNull)
                    return null;
                throw new InvalidOperationException("VMFS6: file descriptor slot is unused/empty");
            }
            Inode I = ParseInode(Raw, Addr, Off);
            InodeCache[Addr.Raw] = I;
            return I;
        }

        private Inode ReadSystemInode(uint Number)
        {
            long Off = checked(SystemDescriptorsOffset + (long)Number * DescriptorSize);
            byte[] Raw = VolumeRead(Off, (int)DescriptorSize);
            if (Vmfs6Format.AllZero(Raw, 0, Raw.Length))
                throw new InvalidOperationException("VMFS6: system descriptor " + Number + " is empty");
            Inode I = ParseInode(Raw, Vmfs6FdAddr.System(Number), Off);
            if (I.Kind != Vmfs6Format.KindSystem)
                throw new InvalidOperationException("VMFS6: system descriptor " + Number + " is not a system file");
            return I;
        }

        private long BlocksPerEntry(int Level)
        {
            long R = 1;
            for (int I = 0; I < Level; I++)
                R = checked(R * PointersPerBlock);
            return R;
        }

        private class MapBuilder
        {
            private readonly Vmfs6Reader Owner;
            private readonly Inode Inode;
            public readonly BlockMap Map = new BlockMap();
            private long Covered;
            private long Span;
            private long Blocks;

            public MapBuilder(Vmfs6Reader Owner, Inode Inode)
            {
                this.Owner = Owner;
                this.Inode = Inode;
                Map.Length = Inode.Length;
            }

            private void Push(long Length, int Kind, long VolumeOffset)
            {
                long Offset = Covered;
                Covered = checked(Covered + Length);
                if (Map.Extents.Count > 0)
                {
                    Extent Last = Map.Extents[Map.Extents.Count - 1];
                    bool Merge = false;
                    if (Last.Kind == Kind)
                    {
                        if (Kind == 2)
                            Merge = true;
                        else if (Kind == 0 || Kind == 1)
                            Merge = Last.VolumeOffset + Last.Length == VolumeOffset;
                    }
                    if (Merge)
                    {
                        Last.Length = checked(Last.Length + Length);
                        return;
                    }
                }
                Map.Extents.Add(new Extent { Offset = Offset, Length = Length, Kind = Kind, VolumeOffset = VolumeOffset });
            }

            private void Clip(long Length)
            {
                while (Map.Extents.Count > 0)
                {
                    Extent Last = Map.Extents[Map.Extents.Count - 1];
                    if (Last.Offset >= Length)
                    {
                        Map.Extents.RemoveAt(Map.Extents.Count - 1);
                    }
                    else
                    {
                        Last.Length = Math.Min(Last.Length, Length - Last.Offset);
                        break;
                    }
                }
                Covered = Math.Min(Covered, Length);
            }

            public void Build()
            {
                if (Inode.Length == 0)
                    return;
                if (Inode.Addressing == 0x10D1)
                {
                    if (Inode.Length > Owner.ResidentCapacity)
                        throw new InvalidOperationException("VMFS6: resident file exceeds descriptor capacity");
                    Push(Inode.Length, 0, checked(Inode.VolumeOffset + Owner.ResidentOffset));
                    return;
                }
                if (Inode.Addressing == 0)
                    throw new InvalidOperationException("VMFS6: non-empty file with no addressing");
                if (Inode.BlockShift >= 63 || (1L << Inode.BlockShift) != Inode.BlockSize)
                    throw new InvalidOperationException("VMFS6: block size does not match block offset shift");
                if (Inode.BlockSize != Owner.FileBlockSize && Inode.BlockSize != Owner.SubBlockSize)
                    throw new InvalidOperationException("VMFS6: unsupported per-file block size " + Inode.BlockSize);
                Span = Inode.BlockSize;
                Blocks = (Inode.Length + Span - 1) / Span;
                int Levels = 0;
                if (Inode.Addressing == 3 || Inode.Addressing == 5) Levels = 1;
                else if (Inode.Addressing == 0x10D0) Levels = 2;
                else if (Inode.Addressing != 1 && Inode.Addressing != 2)
                    throw new InvalidOperationException("VMFS6: unsupported addressing mode");
                long PerEntry = Owner.BlocksPerEntry(Levels);
                long Needed = (Blocks + PerEntry - 1) / PerEntry;
                if (Needed > Inode.Addrs.Length)
                    throw new InvalidOperationException("VMFS6: file needs more address-array entries than the descriptor holds");
                Walk(Levels, Inode.Addrs, 0, (int)Needed, 0);
                Clip(Inode.Length);
            }

            private void Walk(int Level, ulong[] Entries, int EntryStart, int Count, long FirstBlock)
            {
                long PerEntry = Owner.BlocksPerEntry(Level);
                for (int I = 0; I < Count; I++)
                {
                    ulong Raw = Entries[EntryStart + I];
                    long Start = checked(FirstBlock + (long)I * PerEntry);
                    if (Start >= Blocks)
                        break;
                    long Here = Math.Min(PerEntry, Blocks - Start);
                    if (Level == 0)
                    {
                        Leaf(Raw, Start);
                    }
                    else if (Raw == 0)
                    {
                        Push(checked(Here * Span), 2, 0);
                    }
                    else
                    {
                        ulong[] Child = Owner.ReadPointerBlock(Raw);
                        long ChildPerEntry = Owner.BlocksPerEntry(Level - 1);
                        long Needed = (Here + ChildPerEntry - 1) / ChildPerEntry;
                        if (Needed > Child.Length)
                            throw new InvalidOperationException("VMFS6: pointer block does not have enough entries");
                        Walk(Level - 1, Child, 0, (int)Needed, Start);
                    }
                }
            }

            private void Leaf(ulong Raw, long Block)
            {
                long FileOffset = checked(Block * Span);
                Vmfs6Addr A = Vmfs6Addr.Decode(Raw);
                if (A.Kind == Vmfs6AddrKind.Null)
                {
                    Push(Span, 2, 0);
                    return;
                }
                long Base;
                long BlockSize;
                byte Tbz = A.Tbz;
                switch (A.Kind)
                {
                    case Vmfs6AddrKind.SmallFileBlock:
                        if (A.Resource >= (ulong)Owner.SfbPerCluster)
                            throw new InvalidOperationException("VMFS6: small file block resource is outside its cluster");
                        long Number = checked((long)(A.Cluster * (ulong)Owner.SfbPerCluster + A.Resource));
                        Base = checked(Number * Owner.FileBlockSize);
                        BlockSize = Owner.FileBlockSize;
                        break;
                    case Vmfs6AddrKind.LargeFileBlock:
                        BlockSize = 1L << Owner.LfbShift;
                        Base = checked((long)A.Block * BlockSize);
                        break;
                    case Vmfs6AddrKind.SubBlock:
                        Base = Owner.SubBlockOffset((long)A.Cluster, (long)A.Resource);
                        BlockSize = Owner.SubBlockSize;
                        Tbz = 0;
                        break;
                    default:
                        throw new InvalidOperationException("VMFS6: pointer/unknown address where a data block was expected");
                }
                long Within = FileOffset & (BlockSize - 1);
                long Remaining = OwnerFileRemaining(FileOffset);
                long Len = Math.Min(Span, Remaining);
                if (Within + Len > BlockSize)
                    throw new InvalidOperationException("VMFS6: block address backs more bytes than its block holds");
                long VolumeOffset = checked(Base + Within);
                if (VolumeOffset < 0 || Len < 0 || VolumeOffset + Len > Owner.VolumeLength)
                    throw new InvalidOperationException("VMFS6: file data block lies outside the volume");
                int Kind;
                if (Tbz == 0) Kind = 0;
                else if (Tbz == 1) Kind = 1;
                else throw new InvalidOperationException("VMFS6: unsupported to-be-zeroed bitmap 0x" + Tbz.ToString("x"));
                Push(Span, Kind, VolumeOffset);
            }

            private long OwnerFileRemaining(long FileOffset) =>
                Inode.Length > FileOffset ? Inode.Length - FileOffset : 0;
        }

        private BlockMap GetBlockMap(Inode I)
        {
            if (MapCache.TryGetValue(I.Addr.Raw, out BlockMap M))
                return M;
            var B = new MapBuilder(this, I);
            B.Build();
            MapCache[I.Addr.Raw] = B.Map;
            return B.Map;
        }

        private ulong[] ReadPointerBlock(ulong Raw)
        {
            Vmfs6Addr A = Vmfs6Addr.Decode(Raw);
            ResourceFile File;
            switch (A.Kind)
            {
                case Vmfs6AddrKind.SubBlock:
                    if (!Resources.TryGetValue(SysFile.SubBlocks, out File))
                        throw new NeedsResourceException(SysFile.SubBlocks);
                    break;
                case Vmfs6AddrKind.PointerBlock2:
                    if (A.Cluster != 0)
                        throw new InvalidOperationException("VMFS6: pointer block in .pb2.sf outside first cluster is not supported");
                    if (!Resources.TryGetValue(SysFile.PointerBlocks2, out File))
                        throw new NeedsResourceException(SysFile.PointerBlocks2);
                    break;
                case Vmfs6AddrKind.PointerBlock:
                    throw new InvalidOperationException("VMFS6: pointer block in .pbc.sf is not supported");
                default:
                    throw new InvalidOperationException("VMFS6: invalid pointer block address kind");
            }
            if (File.Header.ResourceSize != PointerBlockSize)
                throw new InvalidOperationException("VMFS6: pointer block resource size mismatch");
            long Off = File.Locate(this, (long)A.Cluster, (long)A.Resource);
            byte[] B = VolumeRead(Off, (int)PointerBlockSize);
            ulong[] Entries = new ulong[PointersPerBlock];
            for (int I = 0; I < Entries.Length; I++)
                Entries[I] = Vmfs6Format.ReadU64(B, I * 8);
            return Entries;
        }

        private long SubBlockOffset(long Cluster, long Resource)
        {
            if (!Resources.TryGetValue(SysFile.SubBlocks, out ResourceFile File))
                throw new NeedsResourceException(SysFile.SubBlocks);
            if (File.Header.ResourceSize != SubBlockSize)
                throw new InvalidOperationException("VMFS6: .sbc.sf resource size mismatch");
            return File.Locate(this, Cluster, Resource);
        }

        private ResourceFile OpenResource(SysFile Which, uint Number)
        {
            Inode I = ReadSystemInode(Number);
            BlockMap Map = GetBlockMap(I);
            byte[] Raw = new byte[Vmfs6Format.ResourceHeaderSize];
            Map.ReadInto(this, 0, Raw, 0, Raw.Length, true);
            var H = Vmfs6ResourceHeader.Parse(Raw, Which.ToString());
            return new ResourceFile { Which = Which, Name = Which.ToString(), Map = Map, Header = H };
        }

        private void OpenResources()
        {
            var Pending = new List<KeyValuePair<SysFile, uint>>
            {
                new KeyValuePair<SysFile, uint>(SysFile.PointerBlocks2, 6),
                new KeyValuePair<SysFile, uint>(SysFile.PointerBlocks, 3),
                new KeyValuePair<SysFile, uint>(SysFile.SubBlocks, 4),
                new KeyValuePair<SysFile, uint>(SysFile.FileDescriptors, 2)
            };
            while (Pending.Count > 0)
            {
                var Next = new List<KeyValuePair<SysFile, uint>>();
                bool Progress = false;
                foreach (var P in Pending)
                {
                    try
                    {
                        ResourceFile R = OpenResource(P.Key, P.Value);
                        Resources[P.Key] = R;
                        Progress = true;
                    }
                    catch (NeedsResourceException)
                    {
                        Next.Add(P);
                    }
                }
                if (!Progress)
                    throw new InvalidOperationException("VMFS6: system resource files have circular dependencies");
                Pending = Next;
            }
            // Check .fbb.sf header layout (large + nested small header).
            Inode Fbb = ReadSystemInode(1);
            BlockMap FbbMap = GetBlockMap(Fbb);
            byte[] Raw = new byte[Vmfs6Format.ResourceHeaderSize];
            FbbMap.ReadInto(this, 0, Raw, 0, Raw.Length, true);
            var Large = Vmfs6ResourceHeader.Parse(Raw, ".fbb.sf");
            byte[] RawSmall = new byte[Vmfs6Format.ResourceHeaderSize];
            FbbMap.ReadInto(this, Large.NestedHeaderOffset, RawSmall, 0, RawSmall.Length, true);
            var Small = Vmfs6ResourceHeader.Parse(RawSmall, ".fbb.sf (small)");
            if (Small.ResourcesPerCluster != SfbPerCluster)
                throw new InvalidOperationException("VMFS6: .fbb.sf small blocks per cluster mismatch");
        }

        private void CountHeartbeats()
        {
            if (VolumeLength <= Vmfs6Format.HeartbeatOffset)
                return;
            long Region = Math.Min((long)Vmfs6Format.HeartbeatSlots * Vmfs6Format.MetadataBlockSize,
                VolumeLength - Vmfs6Format.HeartbeatOffset);
            if (Region <= 0)
                return;
            byte[] Raw = new byte[Region];
            VolumeReadInto(Vmfs6Format.HeartbeatOffset, Raw, 0, Raw.Length);
            uint Active = 0;
            for (int Off = 0; Off + 4 <= Raw.Length; Off += Vmfs6Format.MetadataBlockSize)
            {
                uint State = Vmfs6Format.ReadU32(Raw, Off);
                if (State != 0 && State != Vmfs6Format.HeartbeatFree)
                    Active++;
            }
            ActiveHeartbeats = Active;
        }

        private void Open()
        {
            FindPartition();
            OpenLvm();
            OpenFilesystem();
            try
            {
                OpenResources();
                Root = ReadInode(Vmfs6FdAddr.Root);
                if (Root.VolumeOffset != SystemDescriptorsOffset)
                    throw new InvalidOperationException("VMFS6: root descriptor is not at the fixed system descriptor position");
                if (!Root.IsDir)
                    throw new InvalidOperationException("VMFS6: root descriptor is not a directory");
                CountHeartbeats();
            }
            catch (NeedsResourceException E)
            {
                throw new InvalidOperationException("VMFS6: missing system resource " + E.Needed);
            }
        }

        private static bool ProbeLvmStore(IRandomAccessStore Store, long ImageLen, long PartitionOffset)
        {
            long At = PartitionOffset + Vmfs6Format.LvmDeviceHeaderOffset;
            if (At < 0 || At + 12 > ImageLen)
                return false;
            byte[] Sig = new byte[12];
            try { Store.Read(At, Sig, 0, 12); }
            catch { return false; }
            return Vmfs6Format.ReadU32(Sig, 0) == Vmfs6Format.LvmMagic &&
                Vmfs6Format.ReadU32(Sig, 4) == 6;
        }

        public static bool IsVmfs6(ImageData Image)
        {
            if (Image == null || Image.Length < 2L * 1024 * 1024)
                return false;
            try
            {
                IRandomAccessStore Store = Image.ToStore();
                if (ProbeLvmStore(Store, Image.Length, 0))
                    return true;
                foreach (int Sector in new[] { 512, 4096 })
                {
                    List<KeyValuePair<long, long>> Parts;
                    if (!ParseGpt(Store, Image.Length, Sector, out Parts))
                        continue;
                    if (Parts.Count == 1 && ProbeLvmStore(Store, Image.Length, Parts[0].Key))
                        return true;
                    return false;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static List<string> SplitPath(string Path)
        {
            var Parts = new List<string>();
            if (String.IsNullOrEmpty(Path))
                return Parts;
            string P = Path.Replace('\\', '/');
            foreach (string Part in P.Split('/'))
            {
                if (Part.Length == 0 || Part == ".")
                    continue;
                if (Part == "..")
                    throw new InvalidOperationException("VMFS6: '..' path component is not allowed");
                Parts.Add(Part);
            }
            return Parts;
        }

        private string NormalizePath(string Path)
        {
            var Parts = SplitPath(Path);
            return String.Join("/", Parts);
        }

        private List<DirEntry> ReadDirEntries(Inode Dir)
        {
            if (!Dir.IsDir)
                throw new InvalidOperationException("VMFS6: not a directory");
            if (DirCache.TryGetValue(Dir.Addr.Raw, out List<DirEntry> Cached))
                return Cached;
            BlockMap Map = GetBlockMap(Dir);
            if (Map.Length < Vmfs6Format.DirHeaderBlockSize)
                throw new InvalidOperationException("VMFS6: directory is shorter than its header block");
            byte[] Header = new byte[Vmfs6Format.DirHeaderSize];
            Map.ReadInto(this, 0, Header, 0, Header.Length, true);
            uint Version = Vmfs6Format.ReadU32(Header, 0);
            if (Version != Vmfs6Format.DirHeaderVersion)
                throw new InvalidOperationException("VMFS6: unsupported directory header version 0x" + Version.ToString("x8"));
            uint EntryCount = Vmfs6Format.ReadU32(Header, 4);
            uint NumMapBlocks = Vmfs6Format.ReadU32(Header, 12);
            if (NumMapBlocks > Vmfs6Format.DirMaxMapBlocks)
                throw new InvalidOperationException("VMFS6: too many directory allocation map blocks");
            int InHeader = 0;
            if (Vmfs6Format.ReadU32(Header, 0x3B8 + 4) != 0) InHeader++;
            if (Vmfs6Format.ReadU32(Header, 0x4D8 + 4) != 0) InHeader++;
            if (EntryCount < (uint)InHeader)
                throw new InvalidOperationException("VMFS6: directory entry count is smaller than header entries");
            long Expected = EntryCount - (uint)InHeader;

            var Blocks = new List<long>();
            long BlockSize = MetadataBlockSize;
            long Payload = BlockSize - Vmfs6Format.DirBlockHeaderSize;
            long BlocksPerMap = Payload * 2;
            for (long MapIndex = 0; MapIndex < NumMapBlocks; MapIndex++)
            {
                long MapBlock = Vmfs6Format.ReadU32(Header, 0x10 + (int)(MapIndex * 4));
                long MapOffset = checked(Vmfs6Format.DirHeaderBlockSize + MapBlock * BlockSize);
                if (MapOffset + BlockSize > Map.Length)
                    throw new InvalidOperationException("VMFS6: directory allocation map block lies beyond directory");
                byte[] MapRaw = new byte[BlockSize];
                Map.ReadInto(this, MapOffset, MapRaw, 0, MapRaw.Length, true);
                ushort MapType = Vmfs6Format.ReadU16(MapRaw, 2);
                if (MapType != Vmfs6Format.DirBlockTypeAllocMap)
                    throw new InvalidOperationException("VMFS6: directory allocation map block has wrong type");
                long First = MapIndex * BlocksPerMap;
                int Position = 0;
                for (int B = Vmfs6Format.DirBlockHeaderSize; B < BlockSize; B++)
                {
                    byte Byte = MapRaw[B];
                    int[] Nibbles = { Byte >> 4, Byte & 0x0F };
                    foreach (int Code in Nibbles)
                    {
                        if ((Code & 3) == Vmfs6Format.DirBlockTypeEntries)
                            Blocks.Add(First + Position);
                        Position++;
                    }
                }
            }

            var Entries = new List<DirEntry>();
            long SlotsPerBlock = Payload / Vmfs6Format.DirEntrySize;
            foreach (long Block in Blocks)
            {
                long Off = checked(Vmfs6Format.DirHeaderBlockSize + Block * BlockSize);
                if (Off + BlockSize > Map.Length)
                    throw new InvalidOperationException("VMFS6: directory entry block lies beyond directory");
                byte[] Raw = new byte[BlockSize];
                Map.ReadInto(this, Off, Raw, 0, Raw.Length, true);
                ushort BlockType = Vmfs6Format.ReadU16(Raw, 2);
                if (BlockType != Vmfs6Format.DirBlockTypeEntries)
                    throw new InvalidOperationException("VMFS6: directory block mapped as entries has wrong type");
                int TotalSlots = Vmfs6Format.ReadU16(Raw, 4);
                if (TotalSlots > SlotsPerBlock)
                    throw new InvalidOperationException("VMFS6: directory block claims too many slots");
                for (int Slot = 0; Slot < TotalSlots; Slot++)
                {
                    bool Free = (Raw[8 + Slot / 8] & (1 << (Slot % 8))) != 0;
                    if (Free)
                        continue;
                    int SlotOff = Vmfs6Format.DirBlockHeaderSize + Slot * Vmfs6Format.DirEntrySize;
                    uint RawAddr = Vmfs6Format.ReadU32(Raw, SlotOff + 4);
                    if (RawAddr == 0)
                        throw new InvalidOperationException("VMFS6: directory slot marked in use but has no entry");
                    int NameLen = 0;
                    while (NameLen < 256 && Raw[SlotOff + 0x18 + NameLen] != 0)
                        NameLen++;
                    string Name;
                    try
                    {
                        Name = new UTF8Encoding(false, true).GetString(Raw, SlotOff + 0x18, NameLen);
                    }
                    catch
                    {
                        throw new InvalidOperationException("VMFS6: directory entry name is not valid UTF-8");
                    }
                    if (Name.Length == 0 || Name.IndexOf('/') >= 0)
                        throw new InvalidOperationException("VMFS6: directory entry has invalid name");
                    uint Kind = Vmfs6Format.ReadU32(Raw, SlotOff);
                    if (Kind < 2 || Kind > 6)
                        throw new InvalidOperationException("VMFS6: unknown directory entry type " + Kind);
                    Entries.Add(new DirEntry
                    {
                        Name = Name,
                        Addr = Vmfs6FdAddr.FromRaw(RawAddr),
                        Kind = Kind
                    });
                }
            }
            if (Entries.Count != Expected)
                throw new InvalidOperationException("VMFS6: directory entry count mismatch");
            DirCache[Dir.Addr.Raw] = Entries;
            return Entries;
        }

        private Inode Lookup(string Path)
        {
            Inode Cur = Root;
            foreach (string Part in SplitPath(Path))
            {
                if (Cur == null || !Cur.IsDir)
                    return null;
                List<DirEntry> Entries;
                try
                {
                    Entries = ReadDirEntries(Cur);
                }
                catch (InvalidOperationException)
                {
                    Complete = false;
                    return null;
                }
                DirEntry Found = null;
                foreach (DirEntry E in Entries)
                {
                    if (E.Kind == Vmfs6Format.KindSystem)
                        continue;
                    if (String.Equals(E.Name, Part, StringComparison.Ordinal))
                    {
                        Found = E;
                        break;
                    }
                }
                if (Found == null)
                    return null;
                try
                {
                    Cur = ReadInode(Found.Addr);
                }
                catch (InvalidOperationException)
                {
                    Complete = false;
                    return null;
                }
            }
            return Cur;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            Inode Dir;
            try
            {
                Dir = Lookup(Path);
            }
            catch
            {
                Complete = false;
                return Array.Empty<FilesystemEntry>();
            }
            if (Dir == null || !Dir.IsDir)
                return Array.Empty<FilesystemEntry>();
            List<DirEntry> Entries;
            try
            {
                Entries = ReadDirEntries(Dir);
            }
            catch
            {
                Complete = false;
                return Array.Empty<FilesystemEntry>();
            }
            string Norm = NormalizePath(Path);
            var Result = new List<FilesystemEntry>();
            foreach (DirEntry D in Entries)
            {
                if (D.Kind == Vmfs6Format.KindSystem)
                    continue;
                FilesystemItemType Type;
                uint DefaultMode;
                if (D.Kind == Vmfs6Format.KindDirectory)
                {
                    Type = FilesystemItemType.Directory;
                    DefaultMode = 0x1ED;
                }
                else if (D.Kind == Vmfs6Format.KindSymlink)
                {
                    Type = FilesystemItemType.SymLink;
                    DefaultMode = 0x1FF;
                }
                else
                {
                    Type = FilesystemItemType.File;
                    DefaultMode = 0x1A4;
                }
                string FullPath = Norm.Length == 0 ? D.Name : Norm + "/" + D.Name;
                uint U = 0, G = 0, Mode = DefaultMode, Size = 0, LinkCount = 1;
                DateTime Modified = DateTime.MinValue;
                try
                {
                    Inode Child = ReadInode(D.Addr, true);
                    if (Child == null)
                    {
                        Complete = false;
                    }
                    else
                    {
                        U = Child.Uid;
                        G = Child.Gid;
                        Mode = Child.Mode & 0xFFF;
                        LinkCount = Math.Max(1, Child.LinkCount);
                        if (!Child.IsDir)
                            Size = (uint)Math.Min(Child.Length, UInt32.MaxValue);
                        if (Child.MTime != 0)
                            Modified = Vmfs6Format.FromUnix(Child.MTime);
                    }
                }
                catch (InvalidOperationException)
                {
                    Complete = false;
                }
                var E = new FilesystemEntry(Type, FullPath, U, G, Mode, Size)
                {
                    InodeId = D.Addr.Raw,
                    LinkCount = LinkCount
                };
                if (Modified != DateTime.MinValue)
                    E.Modified = Modified;
                Result.Add(E);
            }
            return Result.ToArray();
        }

        public byte[] Read(string Path)
        {
            Inode I;
            try
            {
                I = Lookup(Path);
            }
            catch
            {
                Complete = false;
                return null;
            }
            if (I == null || I.IsDir || I.Kind == Vmfs6Format.KindSymlink ||
                I.Kind == Vmfs6Format.KindRawDeviceMap)
                return null;
            try
            {
                BlockMap Map = GetBlockMap(I);
                if (Map.Length > Int32.MaxValue)
                    return null;
                byte[] Data = new byte[Map.Length];
                Map.ReadInto(this, 0, Data, 0, Data.Length, false);
                return Data;
            }
            catch
            {
                Complete = false;
                return null;
            }
        }

        public string ReadLink(string Path)
        {
            Inode I;
            try
            {
                I = Lookup(Path);
            }
            catch
            {
                Complete = false;
                return null;
            }
            if (I == null || I.Kind != Vmfs6Format.KindSymlink)
                return null;
            if (I.Length < 0 || I.Length > 4096)
            {
                Complete = false;
                return null;
            }
            try
            {
                BlockMap Map = GetBlockMap(I);
                byte[] Data = new byte[Map.Length];
                Map.ReadInto(this, 0, Data, 0, Data.Length, false);
                return new UTF8Encoding(false, true).GetString(Data);
            }
            catch
            {
                Complete = false;
                return null;
            }
        }

        public DeviceInfo ReadDevice(string Path) => null;

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.Uid;
            Group = Root.Gid;
            Mode = Root.Mode & 0xFFF;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            Inode I;
            try
            {
                I = Lookup(Path);
            }
            catch
            {
                return null;
            }
            if (I == null || !I.IsDir)
                return null;
            return "vmfs6:" + I.Addr.Raw.ToString("x");
        }
    }
}
