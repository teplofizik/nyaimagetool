using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsVmDisks
{
    /// <summary>Single sparse VMDK extent (KDMV / streamOptimized), read-only.</summary>
    public sealed class VmdkSparseExtent : IVirtualDiskImage
    {
        private const uint Vmdk4Magic = 0x4B444D56; // "KDMV" as a BE integer
        private const int FlagRgd = 1 << 1;
        private const int FlagZeroGrain = 1 << 2;
        private const int FlagCompress = 1 << 16;
        private const int FlagMarker = 1 << 17;

        public readonly int Version;
        public readonly uint Flags;
        public readonly long CapacitySectors;
        public long VirtualSize { get; }
        public readonly int Granularity;
        public readonly int GranularityBytes;
        public readonly int NumGtesPerGt;
        public readonly bool Compressed;
        public readonly bool HasMarker;
        public readonly bool HasZeroGrain;
        public readonly bool Readable;
        public readonly string UnsupportedReason;

        private readonly ImageData Image;
        private readonly bool OwnImage;
        private readonly long GdOffsetBytes;
        private readonly long L1Size;
        private readonly Dictionary<long, uint> L1Cache = new Dictionary<long, uint>();
        private readonly Dictionary<uint, uint[]> GtCache = new Dictionary<uint, uint[]>();
        private long CachedGrainIndex = -1;
        private byte[] CachedGrainData;
        private IVirtualDiskImage ParentImage;
        private long ParentOffset;

        internal void SetParent(IVirtualDiskImage Parent, long ParentOffset)
        {
            this.ParentImage = Parent;
            this.ParentOffset = ParentOffset;
        }

        private void ReadParent(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (Count <= 0)
                return;
            if (ParentImage != null)
            {
                long ParentPos = ParentOffset + Offset;
                long Available = Math.Max(0L, Math.Min((long)Count, ParentImage.VirtualSize - ParentPos));
                if (Available > 0)
                    ParentImage.ReadBytes(ParentPos, Buffer, BufferOffset, (int)Available);
                if (Available < Count)
                    Array.Clear(Buffer, BufferOffset + (int)Available, Count - (int)Available);
                return;
            }
            Array.Clear(Buffer, BufferOffset, Count);
        }

        private VmdkSparseExtent(ImageData Image, bool OwnImage, int Version, uint Flags,
            long CapacitySectors, long Granularity, int NumGtesPerGt, long GdOffsetBytes,
            int CompressAlgorithm, bool Readable, string UnsupportedReason)
        {
            this.Image = Image;
            this.OwnImage = OwnImage;
            this.Version = Version;
            this.Flags = Flags;
            this.CapacitySectors = CapacitySectors;
            this.VirtualSize = checked(CapacitySectors * 512);
            this.Granularity = (int)Granularity;
            GranularityBytes = checked((int)(Granularity * 512));
            this.NumGtesPerGt = NumGtesPerGt;
            this.GdOffsetBytes = GdOffsetBytes;
            Compressed = (CompressAlgorithm == 1);
            HasMarker = (Flags & FlagMarker) != 0;
            HasZeroGrain = (Flags & FlagZeroGrain) != 0;
            L1Size = (CapacitySectors + (long)NumGtesPerGt * Granularity - 1) /
                ((long)NumGtesPerGt * Granularity);
            this.Readable = Readable;
            this.UnsupportedReason = UnsupportedReason;
        }

        ~VmdkSparseExtent()
        {
            Dispose(false);
        }

        public static bool Detect(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 4))
                return false;
            try
            {
                var B = Image.ReadArray(0, 4);
                return BinaryPrimitives.ReadUInt32BigEndian(B.AsSpan(0, 4)) == Vmdk4Magic;
            }
            catch
            {
                return false;
            }
        }

        public static VmdkSparseExtent TryParse(ImageData Image, bool OwnImage = false)
        {
            if ((Image == null) || (Image.Length < 512))
                return null;
            try
            {
                var H = Image.ReadArray(0, 79);
                if (BinaryPrimitives.ReadUInt32BigEndian(H.AsSpan(0, 4)) != Vmdk4Magic)
                    return null;
                uint Version = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(4, 4));
                if ((Version < 1) || (Version > 3))
                    return null;
                uint Flags = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(8, 4));
                ulong CapacityValue = BinaryPrimitives.ReadUInt64LittleEndian(H.AsSpan(12, 8));
                ulong GranularityValue = BinaryPrimitives.ReadUInt64LittleEndian(H.AsSpan(20, 8));
                uint NumGtesValue = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(44, 4));
                ulong GdOffsetSectors = BinaryPrimitives.ReadUInt64LittleEndian(H.AsSpan(56, 8));
                ushort CompressAlgorithm = BinaryPrimitives.ReadUInt16LittleEndian(H.AsSpan(77, 2));
                if ((CapacityValue == 0) || (CapacityValue > (ulong)Int64.MaxValue / 512) ||
                    (GranularityValue == 0) || (GranularityValue > 0x200000 / 512) ||
                    (NumGtesValue == 0) || (NumGtesValue > 1 << 20))
                    return null;
                if ((ulong)NumGtesValue * GranularityValue > (ulong)Int64.MaxValue)
                    return null;

                bool Readable = true;
                string Reason = null;
                long GdOffsetBytes = (long)(GdOffsetSectors * 512);
                if (GdOffsetSectors == 0xFFFFFFFFFFFFFFFFUL)
                {
                    Readable = false;
                    Reason = "VMDK grain directory stored at end-of-file footer is not supported";
                }
                else if (GdOffsetBytes < 0 || GdOffsetBytes > Image.Length)
                {
                    return null;
                }
                if (CompressAlgorithm != 0 && CompressAlgorithm != 1)
                {
                    Readable = false;
                    Reason = $"unsupported VMDK compression algorithm {CompressAlgorithm}";
                }
                if (Readable)
                {
                    long L1Size = ((long)CapacityValue + (long)NumGtesValue * (long)GranularityValue - 1) /
                        ((long)NumGtesValue * (long)GranularityValue);
                    if ((L1Size <= 0) || (L1Size > (Image.Length - GdOffsetBytes) / 4))
                        return null;
                }
                return new VmdkSparseExtent(Image, OwnImage, (int)Version, Flags,
                    (long)CapacityValue, (long)GranularityValue, (int)NumGtesValue,
                    GdOffsetBytes, CompressAlgorithm, Readable, Reason);
            }
            catch
            {
                return null;
            }
        }

        private uint ReadL1(long Index)
        {
            if (Index < 0 || Index >= L1Size)
                return 0;
            if (L1Cache.TryGetValue(Index, out var Cached))
                return Cached;
            var Bytes = Image.ReadArray(GdOffsetBytes + Index * 4, 4);
            uint Value = BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan(0, 4));
            if (L1Cache.Count >= 4096)
                L1Cache.Clear();
            L1Cache[Index] = Value;
            return Value;
        }

        private uint[] ReadGrainTable(uint TableSectorOffset)
        {
            if (GtCache.TryGetValue(TableSectorOffset, out var Cached))
                return Cached;
            int Size = NumGtesPerGt * 4;
            long Offset = (long)TableSectorOffset * 512;
            if ((Offset < 0) || (Offset + Size > Image.Length))
                throw new InvalidDataException("VMDK grain table is outside the image");
            var Bytes = Image.ReadArray(Offset, Size);
            var Table = new uint[NumGtesPerGt];
            for (int I = 0; I < Table.Length; I++)
                Table[I] = BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan(I * 4, 4));
            if (GtCache.Count >= 16)
                GtCache.Clear();
            GtCache[TableSectorOffset] = Table;
            return Table;
        }

        private uint GetGrainEntry(long GrainIndex, out bool Zero)
        {
            Zero = false;
            long L1Index = GrainIndex / NumGtesPerGt;
            int L2Index = (int)(GrainIndex % NumGtesPerGt);
            uint Table = ReadL1(L1Index);
            if (Table == 0)
                return 0;
            var Gt = ReadGrainTable(Table);
            uint Entry = Gt[L2Index];
            if (HasZeroGrain && Entry == 1)
            {
                Zero = true;
                return 0;
            }
            return Entry;
        }

        private byte[] GetCompressedGrain(long GrainIndex, uint GrainSector)
        {
            if ((CachedGrainIndex == GrainIndex) && (CachedGrainData != null))
                return CachedGrainData;
            long Offset = (long)GrainSector * 512;
            byte[] Compressed;
            if (HasMarker)
            {
                if (Offset + 12 > Image.Length)
                    throw new InvalidDataException("VMDK grain marker is outside the image");
                var Marker = Image.ReadArray(Offset, 12);
                uint Size = BinaryPrimitives.ReadUInt32LittleEndian(Marker.AsSpan(8, 4));
                if ((Size == 0) || (Size > Int32.MaxValue) || (Offset + 12 + Size > Image.Length))
                    throw new InvalidDataException("VMDK compressed grain is invalid");
                Compressed = Image.ReadArray(Offset + 12, (int)Size);
            }
            else
            {
                long Available = Math.Min(GranularityBytes, Image.Length - Offset);
                if (Available <= 0)
                    throw new InvalidDataException("VMDK compressed grain is outside the image");
                Compressed = Image.ReadArray(Offset, (int)Available);
            }

            var Data = new byte[GranularityBytes];
            using (var Input = new MemoryStream(Compressed, 0, Compressed.Length, false))
            using (var Zlib = new DeflateStream(Input, CompressionMode.Decompress))
            {
                int Pos = 0;
                while (Pos < Data.Length)
                {
                    int Read = Zlib.Read(Data, Pos, Data.Length - Pos);
                    if (Read <= 0)
                        break;
                    Pos += Read;
                }
            }
            CachedGrainIndex = GrainIndex;
            CachedGrainData = Data;
            return Data;
        }

        public void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (!Readable)
                throw new InvalidOperationException(UnsupportedReason ?? "VMDK extent is not readable");
            if ((Offset < 0) || (Count < 0) || (Offset + Count > VirtualSize))
                throw new ArgumentOutOfRangeException(nameof(Offset));

            while (Count > 0)
            {
                long GrainIndex = Offset / GranularityBytes;
                int InGrain = (int)(Offset % GranularityBytes);
                int Chunk = Math.Min(Count, GranularityBytes - InGrain);
                uint Entry = GetGrainEntry(GrainIndex, out bool Zero);
                if (Zero)
                {
                    Array.Clear(Buffer, BufferOffset, Chunk);
                }
                else if (Entry == 0)
                {
                    ReadParent(Offset, Buffer, BufferOffset, Chunk);
                }
                else if (Compressed)
                {
                    var Grain = GetCompressedGrain(GrainIndex, Entry);
                    System.Buffer.BlockCopy(Grain, InGrain, Buffer, BufferOffset, Chunk);
                }
                else
                {
                    long DataPos = (long)Entry * 512 + InGrain;
                    if ((DataPos < 0) || (DataPos + Chunk > Image.Length))
                        throw new InvalidDataException("VMDK grain is outside the image");
                    var Data = Image.ReadArray(DataPos, Chunk);
                    System.Buffer.BlockCopy(Data, 0, Buffer, BufferOffset, Chunk);
                }
                Offset += Chunk;
                BufferOffset += Chunk;
                Count -= Chunk;
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool Disposing)
        {
            if (OwnImage && (Image != null))
            {
                try { Image.Dispose(); } catch { }
            }
        }
    }

    internal sealed class VmdkFlatExtent : IVirtualDiskImage
    {
        private readonly ImageData Image;
        private readonly long BaseOffset;
        public long VirtualSize { get; }

        public VmdkFlatExtent(ImageData Image, long BaseOffset, long Size)
        {
            this.Image = Image;
            this.BaseOffset = BaseOffset;
            VirtualSize = Size;
        }

        public void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if ((Offset < 0) || (Count < 0) || (Offset + Count > VirtualSize))
                throw new ArgumentOutOfRangeException(nameof(Offset));
            long Pos = BaseOffset + Offset;
            if ((Pos < 0) || (Pos + Count > Image.Length))
                throw new InvalidDataException("VMDK flat extent is outside the image");
            var Data = Image.ReadArray(Pos, Count);
            System.Buffer.BlockCopy(Data, 0, Buffer, BufferOffset, Count);
        }

        public void Dispose()
        {
            try { Image.Dispose(); } catch { }
        }
    }

    internal sealed class VmdkZeroExtent : IVirtualDiskImage
    {
        public long VirtualSize { get; }
        public VmdkZeroExtent(long Size) { VirtualSize = Size; }
        public void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            Array.Clear(Buffer, BufferOffset, Count);
        public void Dispose() { }
    }

    /// <summary>Flat or sparse VMDK virtual disk (descriptor or monolithic sparse), read-only.</summary>
    public sealed class VmdkImage : IVirtualDiskImage
    {
        private sealed class ExtentSpan
        {
            public long Start;
            public long Length;
            public IVirtualDiskImage Extent;
        }

        public readonly bool SparseSingleFile;
        public readonly bool Compressed;
        public readonly int GrainSizeBytes;
        public readonly int ExtentCount;
        public readonly bool Readable;
        public readonly string UnsupportedReason;
        public readonly int Version;
        public readonly string ParentHint;
        public bool BackingResolved => ParentImage != null;
        public long VirtualSize { get; private set; }

        private readonly List<ExtentSpan> Extents = new List<ExtentSpan>();
        private bool Disposed;
        private IVirtualDiskImage ParentImage;
        private bool OwnParent;
        private ImageData OwnedSource;

        private VmdkImage(bool SparseSingleFile, bool Compressed, int GrainSizeBytes,
            int ExtentCount, bool Readable, string UnsupportedReason, int Version, string ParentHint)
        {
            this.SparseSingleFile = SparseSingleFile;
            this.Compressed = Compressed;
            this.GrainSizeBytes = GrainSizeBytes;
            this.ExtentCount = ExtentCount;
            this.Readable = Readable;
            this.UnsupportedReason = UnsupportedReason;
            this.Version = Version;
            this.ParentHint = ParentHint ?? "";
        }

        private void AddSpan(ExtentSpan Span)
        {
            Extents.Add(Span);
            VirtualSize += Span.Length;
        }

        ~VmdkImage()
        {
            Dispose(false);
        }

        private static bool ResolvePath(string SourceName, string FileName, out string Path)
        {
            Path = null;
            try
            {
                if (System.IO.Path.IsPathRooted(FileName))
                {
                    Path = FileName;
                    return true;
                }
                string Dir = null;
                if (!String.IsNullOrEmpty(SourceName))
                {
                    try { Dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(SourceName)); }
                    catch { Dir = null; }
                }
                if (String.IsNullOrEmpty(Dir))
                    Dir = Environment.CurrentDirectory;
                Path = System.IO.Path.GetFullPath(System.IO.Path.Combine(Dir, FileName));
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool LooksLikeDescriptor(ImageData Image)
        {
            if (Image == null)
                return false;
            try
            {
                int Len = (int)Math.Min(Image.Length, 64 * 1024);
                var Text = Encoding.UTF8.GetString(Image.ReadArray(0, Len));
                if (Text.IndexOf('\0') >= 0)
                    return false;
                return Text.Contains("Disk DescriptorFile") ||
                    Regex.IsMatch(Text, "(?m)^\\s*(RW|RDONLY)\\s+\\d+\\s+\\w+\\s+\"");
            }
            catch
            {
                return false;
            }
        }

        private static string ExtractParentHint(string Text)
        {
            if (String.IsNullOrEmpty(Text))
                return "";
            var M = Regex.Match(Text, "parentFileNameHint\\s*=\\s*\"([^\"]+)\"",
                RegexOptions.IgnoreCase);
            return M.Success ? M.Groups[1].Value : "";
        }

        private static bool TryOpenParent(ImageData Image, string Hint, int Depth,
            out IVirtualDiskImage Parent, out string Error)
        {
            Parent = null;
            Error = null;
            if (String.IsNullOrWhiteSpace(Hint))
                return true;
            if (Depth >= 8)
            {
                Error = "VMDK parent chain is too deep";
                return false;
            }
            if (!ResolvePath(Image.SourceName, Hint.Trim(), out var FullPath) || !File.Exists(FullPath))
            {
                Error = $"parent VMDK '{Hint}' not found";
                return false;
            }
            ImageData Data = null;
            try
            {
                Data = ImageData.OpenFile(FullPath);
                if (VmdkSparseExtent.Detect(Data) || LooksLikeDescriptor(Data))
                {
                    var Child = TryParseInternal(Data, Depth + 1);
                    if ((Child == null) || !Child.Readable)
                    {
                        string ChildReason = Child?.UnsupportedReason ?? "invalid VMDK";
                        Child?.Dispose();
                        Data.Dispose();
                        Error = $"parent VMDK '{Hint}' is not readable: {ChildReason}";
                        return false;
                    }
                    Child.OwnedSource = Data;
                    Parent = Child;
                    return true;
                }
                Parent = new VmdkFlatExtent(Data, 0, Data.Length);
                return true;
            }
            catch (Exception E)
            {
                try { Data?.Dispose(); } catch { }
                Error = $"cannot open parent VMDK '{Hint}': {E.Message}";
                return false;
            }
        }

        private static string ReadSparseDescriptorText(ImageData Image)
        {
            try
            {
                var H = Image.ReadArray(0, 79);
                ulong DescOffset = BinaryPrimitives.ReadUInt64LittleEndian(H.AsSpan(28, 8));
                ulong DescSize = BinaryPrimitives.ReadUInt64LittleEndian(H.AsSpan(36, 8));
                if ((DescSize == 0) || (DescOffset > (ulong)Int64.MaxValue / 512) ||
                    (DescSize > (ulong)Int64.MaxValue / 512))
                    return "";
                long ByteOffset = (long)DescOffset * 512;
                long ByteLength = (long)DescSize * 512;
                if ((ByteOffset < 0) || (ByteOffset >= Image.Length))
                    return "";
                ByteLength = Math.Min(ByteLength, Math.Min(Image.Length - ByteOffset, 1024 * 1024));
                if (ByteLength <= 0)
                    return "";
                return Encoding.UTF8.GetString(Image.ReadArray(ByteOffset, (int)ByteLength));
            }
            catch
            {
                return "";
            }
        }

        public static VmdkImage TryParse(ImageData Image) => TryParseInternal(Image, 0);

        private static VmdkImage TryParseInternal(ImageData Image, int Depth)
        {
            if (Image == null)
                return null;
            if (VmdkSparseExtent.Detect(Image))
            {
                var Extent = VmdkSparseExtent.TryParse(Image, false);
                if (Extent == null)
                    return null;
                string Hint = ExtractParentHint(ReadSparseDescriptorText(Image));
                bool ParentOk = TryOpenParent(Image, Hint, Depth, out var Parent, out var ParentError);
                bool Readable = Extent.Readable && ParentOk;
                string Reason = !Extent.Readable ? Extent.UnsupportedReason : ParentError;
                var Result = new VmdkImage(true, Extent.Compressed, Extent.GranularityBytes,
                    1, Readable, Reason, Extent.Version, Hint);
                Result.AddSpan(new ExtentSpan
                {
                    Start = 0,
                    Length = Extent.VirtualSize,
                    Extent = Extent
                });
                Result.ParentImage = Parent;
                Result.OwnParent = Parent != null;
                if (Readable && (Parent != null))
                    Extent.SetParent(Parent, 0);
                if (!Readable)
                    Result.Dispose();
                return Result;
            }

            if (!LooksLikeDescriptor(Image))
                return null;
            try
            {
                int Len = (int)Math.Min(Image.Length, 1024 * 1024);
                var Text = Encoding.UTF8.GetString(Image.ReadArray(0, Len));
                var LineRegex = new Regex(
                    "^\\s*(RW|RDONLY)\\s+(\\d+)\\s+(\\S+)(?:\\s+\"([^\"]*)\")?(?:\\s+(\\d+))?",
                    RegexOptions.Multiline | RegexOptions.IgnoreCase);
                var Matches = LineRegex.Matches(Text);
                if (Matches.Count == 0)
                    return null;

                var Spans = new List<ExtentSpan>();
                bool Readable = true;
                string Reason = null;
                bool AnyCompressed = false;
                int AnyGrainBytes = 0;
                long Offset = 0;
                foreach (Match M in Matches)
                {
                    long Sectors;
                    if (!Int64.TryParse(M.Groups[2].Value, out Sectors) || Sectors <= 0)
                    {
                        Readable = false;
                        Reason = "invalid VMDK extent size";
                        break;
                    }
                    string Type = M.Groups[3].Value.ToUpperInvariant();
                    string FileName = M.Groups[4].Success ? M.Groups[4].Value : "";
                    long Length = checked(Sectors * 512);
                    IVirtualDiskImage Extent = null;

                    if (Type == "ZERO")
                    {
                        Extent = new VmdkZeroExtent(Length);
                    }
                    else if ((Type == "FLAT") || (Type == "VMFS"))
                    {
                        long FlatOffset = 0;
                        if (Type == "FLAT" && !String.IsNullOrWhiteSpace(M.Groups[5].Value))
                        {
                            if (!Int64.TryParse(M.Groups[5].Value, out FlatOffset) || FlatOffset < 0)
                            {
                                Readable = false;
                                Reason = "invalid VMDK flat extent offset";
                                break;
                            }
                        }
                        if (String.IsNullOrEmpty(FileName) ||
                            !ResolvePath(Image.SourceName, FileName, out var FullPath) || !File.Exists(FullPath))
                        {
                            Readable = false;
                            Reason = $"VMDK extent file '{FileName}' not found";
                            break;
                        }
                        try
                        {
                            var Data = ImageData.OpenFile(FullPath);
                            long Base = FlatOffset * 512;
                            if ((Base < 0) || (Base + Length > Data.Length))
                            {
                                Data.Dispose();
                                Readable = false;
                                Reason = $"VMDK flat extent '{FileName}' is truncated";
                                break;
                            }
                            Extent = new VmdkFlatExtent(Data, Base, Length);
                        }
                        catch (Exception E)
                        {
                            Readable = false;
                            Reason = $"cannot open VMDK extent '{FileName}': {E.Message}";
                            break;
                        }
                    }
                    else if ((Type == "SPARSE") || (Type == "VMFSSPARSE"))
                    {
                        if (String.IsNullOrEmpty(FileName) ||
                            !ResolvePath(Image.SourceName, FileName, out var FullPath) || !File.Exists(FullPath))
                        {
                            Readable = false;
                            Reason = $"VMDK extent file '{FileName}' not found";
                            break;
                        }
                        try
                        {
                            var Data = ImageData.OpenFile(FullPath);
                            var Sparse = VmdkSparseExtent.TryParse(Data, true);
                            if (Sparse == null)
                            {
                                Data.Dispose();
                                Readable = false;
                                Reason = $"VMDK sparse extent '{FileName}' is invalid";
                                break;
                            }
                            if (!Sparse.Readable)
                            {
                                Sparse.Dispose();
                                Readable = false;
                                Reason = Sparse.UnsupportedReason;
                                break;
                            }
                            if (Length > Sparse.VirtualSize)
                            {
                                Sparse.Dispose();
                                Readable = false;
                                Reason = $"VMDK sparse extent '{FileName}' is smaller than declared";
                                break;
                            }
                            Extent = new VmdkSparseWindow(Sparse, Length);
                            AnyCompressed |= Sparse.Compressed;
                            AnyGrainBytes = Sparse.GranularityBytes;
                        }
                        catch (Exception E)
                        {
                            Readable = false;
                            Reason = $"cannot open VMDK extent '{FileName}': {E.Message}";
                            break;
                        }
                    }
                    else
                    {
                        Readable = false;
                        Reason = $"VMDK extent type '{Type}' is not supported";
                        break;
                    }

                    Spans.Add(new ExtentSpan { Start = Offset, Length = Length, Extent = Extent });
                    Offset += Length;
                }

                string ParentHint = ExtractParentHint(Text);
                IVirtualDiskImage Parent = null;
                if (Readable)
                {
                    if (!TryOpenParent(Image, ParentHint, Depth, out Parent, out var ParentError))
                    {
                        Readable = false;
                        Reason = ParentError;
                    }
                }
                var Result = new VmdkImage(false, AnyCompressed, AnyGrainBytes,
                    Spans.Count, Readable, Reason, 0, ParentHint);
                foreach (var Span in Spans)
                    Result.AddSpan(Span);
                Result.ParentImage = Parent;
                Result.OwnParent = Parent != null;
                if (Readable && (Parent != null))
                {
                    foreach (var Span in Spans)
                    {
                        if (Span.Extent is VmdkSparseExtent SparseExtent)
                            SparseExtent.SetParent(Parent, Span.Start);
                        else if (Span.Extent is VmdkSparseWindow SparseWindow)
                            SparseWindow.SetParent(Parent, Span.Start);
                    }
                }
                if (!Readable)
                    Result.Dispose();
                return Result;
            }
            catch
            {
                return null;
            }
        }

        public void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (!Readable)
                throw new InvalidOperationException(UnsupportedReason ?? "VMDK image is not readable");
            if ((Offset < 0) || (Count < 0) || (Offset + Count > VirtualSize))
                throw new ArgumentOutOfRangeException(nameof(Offset));
            while (Count > 0)
            {
                ExtentSpan Span = null;
                foreach (var E in Extents)
                {
                    if ((Offset >= E.Start) && (Offset < E.Start + E.Length))
                    {
                        Span = E;
                        break;
                    }
                }
                if (Span == null)
                {
                    // Descriptor gap: fall back to the parent image or zero.
                    long Next = VirtualSize;
                    foreach (var E in Extents)
                        if (E.Start > Offset && E.Start < Next)
                            Next = E.Start;
                    int ZChunk = (int)Math.Min(Count, Next - Offset);
                    if (ParentImage != null)
                    {
                        long Avail = Math.Max(0L, Math.Min((long)ZChunk, ParentImage.VirtualSize - Offset));
                        if (Avail > 0)
                            ParentImage.ReadBytes(Offset, Buffer, BufferOffset, (int)Avail);
                        if (Avail < ZChunk)
                            Array.Clear(Buffer, BufferOffset + (int)Avail, ZChunk - (int)Avail);
                    }
                    else
                        Array.Clear(Buffer, BufferOffset, ZChunk);
                    Offset += ZChunk;
                    BufferOffset += ZChunk;
                    Count -= ZChunk;
                    continue;
                }
                long Relative = Offset - Span.Start;
                int Chunk = (int)Math.Min(Count, Span.Length - Relative);
                Span.Extent.ReadBytes(Relative, Buffer, BufferOffset, Chunk);
                Offset += Chunk;
                BufferOffset += Chunk;
                Count -= Chunk;
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool Disposing)
        {
            if (Disposed)
                return;
            Disposed = true;
            foreach (var E in Extents)
            {
                try { E.Extent?.Dispose(); } catch { }
            }
            Extents.Clear();
            if (OwnParent && (ParentImage != null))
            {
                try { ParentImage.Dispose(); } catch { }
            }
            ParentImage = null;
            OwnParent = false;
            if (OwnedSource != null)
            {
                try { OwnedSource.Dispose(); } catch { }
                OwnedSource = null;
            }
        }

        private sealed class VmdkSparseWindow : IVirtualDiskImage
        {
            private readonly VmdkSparseExtent Inner;
            public long VirtualSize { get; }

            public VmdkSparseWindow(VmdkSparseExtent Inner, long Size)
            {
                this.Inner = Inner;
                VirtualSize = Size;
            }

            internal void SetParent(IVirtualDiskImage Parent, long ParentOffset) =>
                Inner.SetParent(Parent, ParentOffset);

            public void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
                Inner.ReadBytes(Offset, Buffer, BufferOffset, Count);

            public void Dispose() => Inner.Dispose();
        }
    }

    /// <summary>VMware VMDK virtual disk container (image.vmdk, read-only).</summary>
    public class VmdkImagePlugin : CompositeImagePlugin
    {
        public override string Description => "VMware VMDK virtual disk container (image.vmdk, read-only).";

        public VmdkImagePlugin() : base("image.vmdk", "vmdk")
        {
        }

        public override string DisplayName => "VMware VMDK virtual disk";
        public override string[] Aliases => new[] { "vmdk", "vmware", "vmware-vmdk", "vmfs" };
        public override string[] Extensions => new[] { ".vmdk" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 100;
        public override bool SupportWrite => false;

        public override bool DetectImage(ImageData Image) =>
            VmdkSparseExtent.Detect(Image) || VmdkImage.LooksLikeDescriptor(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Vmdk = VmdkImage.TryParse(Image);
            if ((Vmdk == null) || !Vmdk.Readable)
                return Array.Empty<ContainedImage>();
            var Store = new VirtualDiskStore(Vmdk);
            var Disk = new ImageData(Store, 0, Vmdk.VirtualSize, "disk.img");
            return new[]
            {
                new ContainedImage("disk", ImageKind.Unknown, null, 0, Vmdk.VirtualSize,
                    null, CompressionType.IH_COMP_NONE, null, "VMDK virtual disk",
                    null, false, true, Disk)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Vmdk = VmdkImage.TryParse(Image);
            if (Vmdk == null)
                yield break;
            yield return new KeyValuePair<string, string>("kind",
                Vmdk.SparseSingleFile ? "sparse" : "descriptor");
            yield return new KeyValuePair<string, string>("virtual-size", Vmdk.VirtualSize.ToString());
            yield return new KeyValuePair<string, string>("extents", Vmdk.ExtentCount.ToString());
            if (Vmdk.SparseSingleFile)
            {
                yield return new KeyValuePair<string, string>("version", Vmdk.Version.ToString());
                yield return new KeyValuePair<string, string>("grain-size", Vmdk.GrainSizeBytes.ToString());
                yield return new KeyValuePair<string, string>("compression",
                    Vmdk.Compressed ? "deflate" : "none");
            }
            if (!String.IsNullOrEmpty(Vmdk.ParentHint))
                yield return new KeyValuePair<string, string>("parent-file", Vmdk.ParentHint);
            yield return new KeyValuePair<string, string>("readable", Vmdk.Readable ? "true" : "false");
            if (!Vmdk.Readable && !String.IsNullOrEmpty(Vmdk.UnsupportedReason))
                yield return new KeyValuePair<string, string>("unsupported", Vmdk.UnsupportedReason);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Vmdk = VmdkImage.TryParse(Image);
            if (Vmdk == null)
                return null;
            string Text = Vmdk.SparseSingleFile
                ? $"VMDK sparse virtual disk, {Vmdk.VirtualSize} bytes, grain {Vmdk.GrainSizeBytes}, compression {(Vmdk.Compressed ? "deflate" : "none")}"
                : $"VMDK descriptor virtual disk, {Vmdk.VirtualSize} bytes, {Vmdk.ExtentCount} extent(s)";
            if (!String.IsNullOrEmpty(Vmdk.ParentHint))
                Text += $", parent '{Vmdk.ParentHint}'";
            if (!Vmdk.Readable)
                Text += " (not readable: " + (Vmdk.UnsupportedReason ?? "unsupported") + ")";
            return Text;
        }
    }
}
