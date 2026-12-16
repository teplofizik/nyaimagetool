using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NyaFs.ImageFormat;

namespace NyaFsQcow2
{
    /// <summary>
    /// Read-only QCOW2 (QEMU/KVM virtual disk) parser.
    ///
    /// Supports version 2 and 3, standard and compressed clusters
    /// (raw deflate or zstd), zero clusters and unallocated clusters.
    /// Internal snapshots are transparently ignored (the active L1 table is
    /// exposed). Encryption, external data files, extended L2 entries and
    /// backing files are reported as metadata but not decoded yet.
    /// </summary>
    public sealed class Qcow2Image
    {
        public const uint Magic = 0x514649FB; // "QFI\xfb"
        private const ulong EntryOffsetMask = 0x00FFFFFFFFFFFE00UL;
        private const ulong CompressedFlag = 1UL << 62;

        public readonly int Version;
        public readonly int ClusterBits;
        public readonly int ClusterSize;
        public readonly int L2Bits;
        public readonly int L2Entries;
        public readonly int SubclusterSize;
        public readonly long VirtualSize;
        public readonly uint CryptMethod;
        public readonly uint L1Size;
        public readonly long L1TableOffset;
        public readonly ulong IncompatibleFeatures;
        public readonly ulong CompatibleFeatures;
        public readonly ulong AutoclearFeatures;
        public readonly int HeaderLength;
        public readonly int CompressionType; // 0 = deflate (raw RFC1951), 1 = zstd
        public readonly string BackingFile;
        public readonly uint SnapshotCount;
        public readonly bool Readable;
        public readonly string UnsupportedReason;
        public readonly bool Dirty;
        public readonly bool ExtendedL2;
        public bool BackingResolved => (BackingQcow != null) || (BackingRaw != null);

        private readonly ImageData Image;
        private Qcow2Image BackingQcow;
        private ImageData BackingRaw;
        private ImageData OwnedSource;
        private readonly Dictionary<ulong, ulong> L1Cache = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, byte[]> L2Cache = new Dictionary<ulong, byte[]>();
        private long CachedClusterIndex = -1;
        private byte[] CachedClusterData;

        private Qcow2Image(ImageData Image, int Version, int ClusterBits, long VirtualSize,
            uint CryptMethod, uint L1Size, long L1TableOffset, ulong IncompatibleFeatures,
            ulong CompatibleFeatures, ulong AutoclearFeatures, int HeaderLength,
            int CompressionType, string BackingFile, uint SnapshotCount,
            bool Readable, string UnsupportedReason, bool Dirty, bool ExtendedL2,
            Qcow2Image BackingQcow, ImageData BackingRaw)
        {
            this.Image = Image;
            this.Version = Version;
            this.ClusterBits = ClusterBits;
            ClusterSize = 1 << ClusterBits;
            this.ExtendedL2 = ExtendedL2;
            L2Bits = ClusterBits - (ExtendedL2 ? 4 : 3);
            L2Entries = 1 << L2Bits;
            SubclusterSize = ExtendedL2 ? (ClusterSize / 32) : ClusterSize;
            this.VirtualSize = VirtualSize;
            this.CryptMethod = CryptMethod;
            this.L1Size = L1Size;
            this.L1TableOffset = L1TableOffset;
            this.IncompatibleFeatures = IncompatibleFeatures;
            this.CompatibleFeatures = CompatibleFeatures;
            this.AutoclearFeatures = AutoclearFeatures;
            this.HeaderLength = HeaderLength;
            this.CompressionType = CompressionType;
            this.BackingFile = BackingFile ?? "";
            this.SnapshotCount = SnapshotCount;
            this.Readable = Readable;
            this.UnsupportedReason = UnsupportedReason;
            this.Dirty = Dirty;
            this.BackingQcow = BackingQcow;
            this.BackingRaw = BackingRaw;
        }

        ~Qcow2Image()
        {
            Dispose(false);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool Disposing)
        {
            var Bq = BackingQcow;
            BackingQcow = null;
            if (Bq != null)
            {
                Bq.Dispose();
            }
            var Br = BackingRaw;
            BackingRaw = null;
            if (Br != null)
            {
                try { Br.Dispose(); } catch { }
            }
            var Owned = OwnedSource;
            OwnedSource = null;
            if (Owned != null)
            {
                try { Owned.Dispose(); } catch { }
            }
        }

        public static bool Detect(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 8))
                return false;
            try
            {
                var Head = Image.ReadArray(0, 8);
                uint MagicValue = BinaryPrimitives.ReadUInt32BigEndian(Head.AsSpan(0, 4));
                uint Version = BinaryPrimitives.ReadUInt32BigEndian(Head.AsSpan(4, 4));
                return (MagicValue == Magic) && ((Version == 2) || (Version == 3));
            }
            catch
            {
                return false;
            }
        }

        public static Qcow2Image TryParse(ImageData Image) => TryParseInternal(Image, 0);

        private static Qcow2Image TryParseInternal(ImageData Image, int BackingDepth)
        {
            if ((Image == null) || (Image.Length < 72) || (BackingDepth > 8))
                return null;
            try
            {
                var Head = Image.ReadArray(0, 72);
                if (BinaryPrimitives.ReadUInt32BigEndian(Head.AsSpan(0, 4)) != Magic)
                    return null;

                int Version = (int)BinaryPrimitives.ReadUInt32BigEndian(Head.AsSpan(4, 4));
                if ((Version != 2) && (Version != 3))
                    return null;

                ulong BackingOffset = BinaryPrimitives.ReadUInt64BigEndian(Head.AsSpan(8, 8));
                uint BackingSize = BinaryPrimitives.ReadUInt32BigEndian(Head.AsSpan(16, 4));
                uint ClusterBitsValue = BinaryPrimitives.ReadUInt32BigEndian(Head.AsSpan(20, 4));
                if ((ClusterBitsValue < 9) || (ClusterBitsValue > 21))
                    return null;
                int ClusterBits = (int)ClusterBitsValue;
                int ClusterSize = 1 << ClusterBits;

                ulong VirtualSizeValue = BinaryPrimitives.ReadUInt64BigEndian(Head.AsSpan(24, 8));
                if (VirtualSizeValue > (ulong)Int64.MaxValue)
                    return null;
                long VirtualSize = (long)VirtualSizeValue;

                uint CryptMethod = BinaryPrimitives.ReadUInt32BigEndian(Head.AsSpan(32, 4));
                uint L1Size = BinaryPrimitives.ReadUInt32BigEndian(Head.AsSpan(36, 4));
                ulong L1OffsetValue = BinaryPrimitives.ReadUInt64BigEndian(Head.AsSpan(40, 8));
                if (L1OffsetValue > (ulong)Int64.MaxValue)
                    return null;
                long L1Offset = (long)L1OffsetValue;
                if ((L1Size > 0) &&
                    ((L1Offset % ClusterSize) != 0 ||
                     ((long)L1Size > (Image.Length - L1Offset) / 8) ||
                     ((long)L1Size * 8 > Int32.MaxValue)))
                    return null;

                ulong Incompatible = 0;
                ulong Compatible = 0;
                ulong Autoclear = 0;
                int HeaderLength = 72;
                int CompressionType = 0;
                if (Version == 3)
                {
                    if (Image.Length < 104)
                        return null;
                    var V3 = Image.ReadArray(0, 104);
                    Incompatible = BinaryPrimitives.ReadUInt64BigEndian(V3.AsSpan(72, 8));
                    Compatible = BinaryPrimitives.ReadUInt64BigEndian(V3.AsSpan(80, 8));
                    Autoclear = BinaryPrimitives.ReadUInt64BigEndian(V3.AsSpan(88, 8));
                    uint HeaderLengthValue = BinaryPrimitives.ReadUInt32BigEndian(V3.AsSpan(100, 4));
                    if ((HeaderLengthValue < 104) || (HeaderLengthValue > (uint)ClusterSize) ||
                        ((HeaderLengthValue % 8) != 0))
                        return null;
                    HeaderLength = (int)HeaderLengthValue;

                    if ((Incompatible & (1UL << 3)) != 0)
                    {
                        if ((HeaderLength < 105) || (Image.Length < 105))
                            return null;
                        var TypeByte = Image.ReadArray(104, 1);
                        CompressionType = TypeByte[0];
                    }
                }

                string BackingFile = "";
                if (BackingOffset != 0 && BackingSize > 0)
                {
                    if (BackingSize > 1023 || BackingOffset > (ulong)Int64.MaxValue ||
                        (long)BackingOffset + BackingSize > Image.Length)
                        return null;
                    var BackingBytes = Image.ReadArray((long)BackingOffset, (int)BackingSize);
                    BackingFile = Encoding.UTF8.GetString(BackingBytes).TrimEnd('\0');
                }

                bool Dirty = (Incompatible & 1UL) != 0;
                bool ExtendedL2 = (Incompatible & (1UL << 4)) != 0;
                if (ExtendedL2 && (ClusterBits < 14))
                    return null;
                string Reason = null;
                bool Readable = true;
                if (CryptMethod != 0)
                {
                    Readable = false;
                    Reason = (CryptMethod == 1) ? "AES encryption is not supported" :
                        ((CryptMethod == 2) ? "LUKS encryption is not supported" : $"encryption method {CryptMethod} is not supported");
                }
                else if ((Incompatible & (1UL << 1)) != 0)
                {
                    Readable = false;
                    Reason = "image has the corrupt feature flag";
                }
                else if ((Incompatible & (1UL << 2)) != 0)
                {
                    Readable = false;
                    Reason = "external data files are not supported";
                }
                else if ((Incompatible & ~0x1FUL) != 0)
                {
                    Readable = false;
                    Reason = $"unknown incompatible feature bits 0x{Incompatible:x}";
                }
                else if ((Incompatible & (1UL << 3)) != 0)
                {
                    if (CompressionType == 1)
                        CompressionType = 1;
                    else
                    {
                        Readable = false;
                        Reason = $"unsupported compression type {CompressionType}";
                        CompressionType = 0;
                    }
                }
                else if (CompressionType != 0)
                {
                    Readable = false;
                    Reason = $"compression type {CompressionType} without compression feature bit";
                    CompressionType = 0;
                }

                Qcow2Image BackingQcow = null;
                ImageData BackingRaw = null;
                if (Readable && !String.IsNullOrEmpty(BackingFile))
                {
                    string BackingPath = ResolveBackingPath(BackingFile, Image.SourceName);
                    if ((BackingPath == null) || !File.Exists(BackingPath))
                    {
                        Readable = false;
                        Reason = $"backing file '{BackingFile}' not found";
                    }
                    else
                    {
                        ImageData BackingData = null;
                        try
                        {
                            BackingData = ImageData.OpenFile(BackingPath);
                            if (Qcow2Image.Detect(BackingData))
                            {
                                var Child = TryParseInternal(BackingData, BackingDepth + 1);
                                if ((Child == null) || !Child.Readable)
                                {
                                    string ChildReason = Child?.UnsupportedReason ?? "invalid QCOW2 backing";
                                    Child?.Dispose();
                                    BackingData.Dispose();
                                    BackingData = null;
                                    Readable = false;
                                    Reason = $"backing file '{BackingFile}' is not readable: {ChildReason}";
                                }
                                else
                                {
                                    Child.OwnedSource = BackingData;
                                    BackingQcow = Child;
                                    BackingData = null;
                                }
                            }
                            else
                            {
                                BackingRaw = BackingData;
                                BackingData = null;
                            }
                        }
                        catch (Exception E)
                        {
                            try { BackingData?.Dispose(); } catch { }
                            Readable = false;
                            Reason = $"backing file '{BackingFile}' cannot be opened: {E.Message}";
                        }
                    }
                }

                uint Snapshots = BinaryPrimitives.ReadUInt32BigEndian(Head.AsSpan(60, 4));
                return new Qcow2Image(Image, Version, ClusterBits, VirtualSize, CryptMethod,
                    L1Size, L1Offset, Incompatible, Compatible, Autoclear, HeaderLength,
                    CompressionType, BackingFile, Snapshots, Readable, Reason, Dirty,
                    ExtendedL2, BackingQcow, BackingRaw);
            }
            catch
            {
                return null;
            }
        }

        private static string ResolveBackingPath(string BackingFile, string SourceName)
        {
            try
            {
                var Name = (BackingFile ?? "").Trim();
                if (Name.Length == 0)
                    return null;
                if (System.IO.Path.IsPathRooted(Name))
                    return Name;
                string Dir = null;
                if (!String.IsNullOrEmpty(SourceName))
                {
                    try { Dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(SourceName)); }
                    catch { Dir = null; }
                }
                if (String.IsNullOrEmpty(Dir))
                    Dir = Environment.CurrentDirectory;
                return System.IO.Path.GetFullPath(System.IO.Path.Combine(Dir, Name));
            }
            catch
            {
                return null;
            }
        }

        public void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (!Readable)
                throw new InvalidOperationException(UnsupportedReason ?? "QCOW2 image is not readable");
            if ((Offset < 0) || (Count < 0) || (Offset + Count > VirtualSize))
                throw new ArgumentOutOfRangeException(nameof(Offset));

            while (Count > 0)
            {
                long ClusterIndex = Offset >> ClusterBits;
                int InCluster = (int)(Offset & (ClusterSize - 1));
                int Chunk = Math.Min(Count, ClusterSize - InCluster);
                ReadClusterSlice(ClusterIndex, InCluster, Buffer, BufferOffset, Chunk);
                Offset += Chunk;
                BufferOffset += Chunk;
                Count -= Chunk;
            }
        }

        private ulong ReadL1Entry(ulong Index)
        {
            if (Index >= L1Size)
                return 0;
            if (L1Cache.TryGetValue(Index, out var Cached))
                return Cached;

            long Offset = checked(L1TableOffset + (long)Index * 8);
            var Bytes = Image.ReadArray(Offset, 8);
            ulong Value = BinaryPrimitives.ReadUInt64BigEndian(Bytes.AsSpan(0, 8));
            if (L1Cache.Count >= 4096)
                L1Cache.Clear();
            L1Cache[Index] = Value;
            return Value;
        }

        private byte[] ReadL2Table(ulong TableOffset)
        {
            if (L2Cache.TryGetValue(TableOffset, out var Cached))
                return Cached;
            if ((TableOffset > (ulong)Int64.MaxValue) ||
                ((long)TableOffset + ClusterSize > Image.Length))
                throw new InvalidDataException("QCOW2 L2 table is outside the image");

            var Table = Image.ReadArray((long)TableOffset, ClusterSize);
            if (L2Cache.Count >= 32)
                L2Cache.Clear();
            L2Cache[TableOffset] = Table;
            return Table;
        }

        private void ReadBacking(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (Count <= 0)
                return;
            if (BackingQcow != null)
            {
                long Available = Math.Max(0L, Math.Min((long)Count, BackingQcow.VirtualSize - Offset));
                if (Available > 0)
                    BackingQcow.ReadBytes(Offset, Buffer, BufferOffset, (int)Available);
                if (Available < Count)
                    Array.Clear(Buffer, BufferOffset + (int)Available, Count - (int)Available);
                return;
            }
            if (BackingRaw != null)
            {
                long Available = Math.Max(0L, Math.Min((long)Count, BackingRaw.Length - Offset));
                if (Available > 0)
                {
                    var Data = BackingRaw.ReadArray(Offset, (int)Available);
                    System.Buffer.BlockCopy(Data, 0, Buffer, BufferOffset, (int)Available);
                }
                if (Available < Count)
                    Array.Clear(Buffer, BufferOffset + (int)Available, Count - (int)Available);
                return;
            }
            Array.Clear(Buffer, BufferOffset, Count);
        }

        private void ReadStandardCluster(long ClusterIndex, int InCluster, byte[] Buffer,
            int BufferOffset, int Count, ulong Entry)
        {
            long GuestOffset = ClusterIndex * ClusterSize + InCluster;

            if (Entry == 0)
            {
                ReadBacking(GuestOffset, Buffer, BufferOffset, Count);
                return;
            }

            if ((Entry & CompressedFlag) != 0)
            {
                var Cluster = GetDecompressedCluster(ClusterIndex, Entry);
                System.Buffer.BlockCopy(Cluster, InCluster, Buffer, BufferOffset, Count);
                return;
            }

            // Standard cluster: bit 0 is the "reads as zeros" flag (v3).
            if ((Entry & 1UL) != 0)
            {
                Array.Clear(Buffer, BufferOffset, Count);
                return;
            }

            ulong HostOffset = Entry & EntryOffsetMask;
            if (HostOffset == 0)
            {
                ReadBacking(GuestOffset, Buffer, BufferOffset, Count);
                return;
            }
            if ((HostOffset % (ulong)ClusterSize) != 0)
                throw new InvalidDataException("QCOW2 cluster offset is not cluster aligned");
            if ((HostOffset > (ulong)Int64.MaxValue) ||
                ((long)HostOffset + ClusterSize > Image.Length))
                throw new InvalidDataException("QCOW2 cluster is outside the image");

            var Data = Image.ReadArray((long)HostOffset + InCluster, Count);
            System.Buffer.BlockCopy(Data, 0, Buffer, BufferOffset, Count);
        }

        private void ReadClusterSlice(long ClusterIndex, int InCluster, byte[] Buffer,
            int BufferOffset, int Count)
        {
            ulong L1Index = (ulong)ClusterIndex >> L2Bits;
            ulong L1Entry = ReadL1Entry(L1Index);
            ulong L2Offset = L1Entry & EntryOffsetMask;
            long GuestOffset = ClusterIndex * ClusterSize + InCluster;
            if (L2Offset == 0)
            {
                ReadBacking(GuestOffset, Buffer, BufferOffset, Count);
                return;
            }

            var L2Table = ReadL2Table(L2Offset);
            int L2Index = (int)(ClusterIndex & (L2Entries - 1));
            if (ExtendedL2)
            {
                int Base = L2Index * 16;
                ulong First = BinaryPrimitives.ReadUInt64BigEndian(L2Table.AsSpan(Base, 8));
                ulong Bitmap = BinaryPrimitives.ReadUInt64BigEndian(L2Table.AsSpan(Base + 8, 8));

                if ((First & CompressedFlag) != 0)
                {
                    var Cluster = GetDecompressedCluster(ClusterIndex, First);
                    System.Buffer.BlockCopy(Cluster, InCluster, Buffer, BufferOffset, Count);
                    return;
                }

                int SubSize = ClusterSize / 32;
                ulong HostOffset = First & EntryOffsetMask;
                bool HostValidated = false;
                int Pos = InCluster;
                int BufPos = BufferOffset;
                int Remaining = Count;
                while (Remaining > 0)
                {
                    int SubIndex = Pos / SubSize;
                    int SubOff = Pos % SubSize;
                    int Chunk = Math.Min(Remaining, SubSize - SubOff);
                    bool ZeroFlag = (Bitmap & (1UL << (32 + SubIndex))) != 0;
                    bool Allocated = (Bitmap & (1UL << SubIndex)) != 0;
                    if (ZeroFlag)
                    {
                        Array.Clear(Buffer, BufPos, Chunk);
                    }
                    else if (Allocated)
                    {
                        if ((HostOffset == 0) || ((HostOffset % (ulong)ClusterSize) != 0))
                            throw new InvalidDataException("QCOW2 extended L2 cluster offset is invalid");
                        if (!HostValidated)
                        {
                            if ((HostOffset > (ulong)Int64.MaxValue) ||
                                ((long)HostOffset + ClusterSize > Image.Length))
                                throw new InvalidDataException("QCOW2 cluster is outside the image");
                            HostValidated = true;
                        }
                        var Data = Image.ReadArray((long)HostOffset + Pos, Chunk);
                        System.Buffer.BlockCopy(Data, 0, Buffer, BufPos, Chunk);
                    }
                    else
                    {
                        ReadBacking(ClusterIndex * ClusterSize + Pos, Buffer, BufPos, Chunk);
                    }
                    Pos += Chunk;
                    BufPos += Chunk;
                    Remaining -= Chunk;
                }
                return;
            }

            ulong Entry = BinaryPrimitives.ReadUInt64BigEndian(L2Table.AsSpan(L2Index * 8, 8));
            ReadStandardCluster(ClusterIndex, InCluster, Buffer, BufferOffset, Count, Entry);
        }

        private byte[] GetDecompressedCluster(long ClusterIndex, ulong Entry)
        {
            if ((CachedClusterIndex == ClusterIndex) && (CachedClusterData != null))
                return CachedClusterData;

            int X = 62 - (ClusterBits - 8);
            int SizeBits = ClusterBits - 8;
            ulong OffsetMask = (1UL << X) - 1;
            ulong SizeMask = (1UL << SizeBits) - 1;
            ulong CompressedOffset = Entry & OffsetMask;
            long Additional = (long)((Entry >> X) & SizeMask);
            long CompressedSize = (Additional + 1) * 512 - (long)(CompressedOffset & 511);
            if ((CompressedOffset > (ulong)Int64.MaxValue) || (CompressedSize <= 0) ||
                (CompressedSize > Int32.MaxValue) ||
                ((long)CompressedOffset + CompressedSize > Image.Length))
                throw new InvalidDataException("QCOW2 compressed cluster is outside the image");

            var Compressed = Image.ReadArray((long)CompressedOffset, (int)CompressedSize);
            var Data = new byte[ClusterSize];
            using (var Input = new MemoryStream(Compressed, 0, (int)CompressedSize, false))
            {
                Stream Decompressor = (CompressionType == 1)
                    ? (Stream)new ZstdSharp.DecompressionStream(Input)
                    : new DeflateStream(Input, CompressionMode.Decompress);
                using (Decompressor)
                {
                    int Pos = 0;
                    while (Pos < Data.Length)
                    {
                        int Read = Decompressor.Read(Data, Pos, Data.Length - Pos);
                        if (Read <= 0)
                            break;
                        Pos += Read;
                    }
                }
            }

            CachedClusterIndex = ClusterIndex;
            CachedClusterData = Data;
            return Data;
        }
    }
}
