using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsVmDisks
{
    /// <summary>Microsoft Virtual PC / Hyper-V VHD (v1) fixed or dynamic disk, read-only.</summary>
    public sealed class VhdImage : IVirtualDiskImage
    {
        private const uint VHD_FIXED = 2;
        private const uint VHD_DYNAMIC = 3;
        private const uint VHD_DIFFERENCING = 4;
        private const long VHD_MAX_GEOMETRY = 65535L * 16 * 255;

        public readonly bool Fixed;
        public long VirtualSize { get; }
        public readonly int BlockSize;
        public readonly uint MaxEntries;
        public readonly long TableOffset;
        public readonly int BitmapSize;
        public readonly uint DiskType;
        public readonly string CreatorApp;
        public readonly string Uuid;
        public readonly string ParentName;
        public bool BackingResolved => (ParentVhd != null) || (ParentRaw != null);
        public readonly bool Readable;
        public readonly string UnsupportedReason;

        private readonly ImageData Image;
        private VhdImage ParentVhd;
        private ImageData ParentRaw;
        private ImageData OwnedSource;
        private readonly Dictionary<uint, uint> BatCache = new Dictionary<uint, uint>();
        private byte[] CachedBlock;
        private uint CachedBlockIndex = uint.MaxValue;

        private VhdImage(ImageData Image, bool Fixed, long VirtualSize, uint DiskType,
            int BlockSize, uint MaxEntries, long TableOffset, int BitmapSize,
            string CreatorApp, string Uuid, string ParentName, bool Readable, string UnsupportedReason)
        {
            this.Image = Image;
            this.Fixed = Fixed;
            this.VirtualSize = VirtualSize;
            this.DiskType = DiskType;
            this.BlockSize = BlockSize;
            this.MaxEntries = MaxEntries;
            this.TableOffset = TableOffset;
            this.BitmapSize = BitmapSize;
            this.CreatorApp = CreatorApp ?? "";
            this.Uuid = Uuid ?? "";
            this.ParentName = ParentName ?? "";
            this.Readable = Readable;
            this.UnsupportedReason = UnsupportedReason;
        }

        public static bool Detect(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 512))
                return false;
            try
            {
                return IsCookie(Image.ReadArray(0, 8)) ||
                    IsCookie(Image.ReadArray(Image.Length - 512, 8));
            }
            catch
            {
                return false;
            }
        }

        private static bool IsCookie(byte[] Bytes) =>
            (Bytes != null) && (Bytes.Length >= 8) &&
            Encoding.ASCII.GetString(Bytes, 0, 8) == "conectix";

        private static uint Checksum(byte[] Data, int Size, int ChecksumOffset)
        {
            uint Sum = 0;
            for (int I = 0; I < Size; I++)
                Sum += (I >= ChecksumOffset && I < ChecksumOffset + 4) ? 0u : Data[I];
            return ~Sum;
        }

        public static VhdImage TryParse(ImageData Image) => TryParseInternal(Image, 0);

        private static VhdImage TryParseInternal(ImageData Image, int Depth)
        {
            if ((Image == null) || (Image.Length < 512) || (Depth > 8))
                return null;
            try
            {
                byte[] Footer = null;
                bool AtStart = false;
                var First = Image.ReadArray(0, 512);
                if (IsCookie(First))
                {
                    Footer = First;
                    AtStart = true;
                }
                else
                {
                    var Last = Image.ReadArray(Image.Length - 512, 512);
                    if (IsCookie(Last))
                        Footer = Last;
                }
                if (Footer == null)
                    return null;

                uint StoredCrc = BinaryPrimitives.ReadUInt32BigEndian(Footer.AsSpan(64, 4));
                if (Checksum(Footer, 512, 64) != StoredCrc)
                    return null;

                uint DiskType = BinaryPrimitives.ReadUInt32BigEndian(Footer.AsSpan(60, 4));
                if ((DiskType != VHD_FIXED) && (DiskType != VHD_DYNAMIC) && (DiskType != VHD_DIFFERENCING))
                    return null;

                string Creator = Encoding.ASCII.GetString(Footer, 0, 8);
                string CreatorApp = Encoding.ASCII.GetString(Footer, 28, 4);
                ulong CurrentSizeValue = BinaryPrimitives.ReadUInt64BigEndian(Footer.AsSpan(48, 8));
                if (CurrentSizeValue > (ulong)Int64.MaxValue)
                    return null;
                long CurrentSize = (long)CurrentSizeValue;
                int Heads = Footer[58];
                int Secs = Footer[59];
                int Cyls = BinaryPrimitives.ReadUInt16BigEndian(Footer.AsSpan(56, 2));
                long ChsSectors = (long)Cyls * Heads * Secs;
                long CurrentSectors = CurrentSize / 512;
                bool IgnoreSize = (CreatorApp == "vpc ") || (CreatorApp == "qemu");
                long Sectors = (!IgnoreSize || (ChsSectors == VHD_MAX_GEOMETRY) || (ChsSectors <= 0))
                    ? CurrentSectors : ChsSectors;
                if (Sectors <= 0)
                    return null;
                long VirtualSize = checked(Sectors * 512);
                string Uuid = Convert.ToHexString(Footer.AsSpan(68, 16).ToArray()).ToLowerInvariant();

                if (DiskType == VHD_FIXED)
                {
                    if (AtStart)
                        return null;
                    // The 512-byte footer trails the fixed raw payload.
                    bool Readable = (VirtualSize <= Image.Length - 512);
                    return new VhdImage(Image, true, VirtualSize, DiskType, 0, 0, 0, 0,
                        CreatorApp, Uuid, "", Readable, Readable ? null : "fixed VHD data is truncated");
                }

                ulong DataOffsetValue = BinaryPrimitives.ReadUInt64BigEndian(Footer.AsSpan(16, 8));
                if ((DataOffsetValue > (ulong)Int64.MaxValue) ||
                    ((long)DataOffsetValue + 1024 > Image.Length))
                    return null;
                long HeaderOffset = (long)DataOffsetValue;
                var Header = Image.ReadArray(HeaderOffset, 1024);
                if (Encoding.ASCII.GetString(Header, 0, 8) != "cxsparse")
                    return null;
                uint HeaderCrc = BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(36, 4));
                if (Checksum(Header, 1024, 36) != HeaderCrc)
                    return null;

                ulong TableOffsetValue = BinaryPrimitives.ReadUInt64BigEndian(Header.AsSpan(16, 8));
                uint MaxEntries = BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(28, 4));
                uint BlockSizeValue = BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(32, 4));
                if ((BlockSizeValue < 512) || (BlockSizeValue > (1u << 30)) ||
                    !IsPowerOfTwo(BlockSizeValue) || (MaxEntries == 0) ||
                    (TableOffsetValue > (ulong)Int64.MaxValue))
                    return null;
                long TableOffset = (long)TableOffsetValue;
                if ((TableOffset + (long)MaxEntries * 4) > Image.Length)
                    return null;
                int BlockSize = (int)BlockSizeValue;
                int BitmapSize = (int)(((BlockSize / (8 * 512)) + 511) & ~511);
                if (VirtualSize > (long)MaxEntries * BlockSize)
                    return null;

                string ParentName = "";
                for (int I = 0; I < 256; I++)
                {
                    byte Hi = Header[64 + I * 2];
                    byte Lo = Header[64 + I * 2 + 1];
                    if ((Hi == 0) && (Lo == 0))
                        break;
                    ParentName += (char)((Hi << 8) | Lo);
                }

                bool IsDifferencing = (DiskType == VHD_DIFFERENCING);
                bool Supported = (DiskType == VHD_DYNAMIC) || IsDifferencing;
                string Reason = null;
                if (Supported)
                {
                    // Verify the BAT points to blocks that fit inside the file.
                    for (uint I = 0; I < MaxEntries; I++)
                    {
                        uint Entry = BinaryPrimitives.ReadUInt32BigEndian(
                            Image.ReadArray(TableOffset + (long)I * 4, 4).AsSpan(0, 4));
                        if (Entry == 0xFFFFFFFFu)
                            continue;
                        long End = (long)Entry * 512 + BitmapSize + BlockSize;
                        if (End > Image.Length)
                        {
                            Supported = false;
                            Reason = "VHD block allocation table points outside the image";
                            break;
                        }
                    }
                }

                VhdImage ParentVhd = null;
                ImageData ParentRaw = null;
                if (Supported && IsDifferencing)
                {
                    if (String.IsNullOrEmpty(ParentName))
                    {
                        Supported = false;
                        Reason = "differencing VHD has no parent name";
                    }
                    else
                    {
                        string ParentPath = ResolveBackingPath(ParentName, Image.SourceName);
                        if ((ParentPath == null) || !File.Exists(ParentPath))
                        {
                            Supported = false;
                            Reason = $"parent VHD '{ParentName}' not found";
                        }
                        else
                        {
                            ImageData ParentData = null;
                            try
                            {
                                ParentData = ImageData.OpenFile(ParentPath);
                                if (VhdImage.Detect(ParentData))
                                {
                                    var Parent = TryParseInternal(ParentData, Depth + 1);
                                    if ((Parent == null) || !Parent.Readable)
                                    {
                                        string ParentReason = Parent?.UnsupportedReason ?? "invalid VHD";
                                        Parent?.Dispose();
                                        ParentData.Dispose();
                                        Supported = false;
                                        Reason = $"parent VHD '{ParentName}' is not readable: {ParentReason}";
                                    }
                                    else
                                    {
                                        Parent.OwnedSource = ParentData;
                                        ParentVhd = Parent;
                                    }
                                }
                                else
                                {
                                    ParentRaw = ParentData;
                                    ParentData = null;
                                }
                            }
                            catch (Exception E)
                            {
                                try { ParentData?.Dispose(); } catch { }
                                Supported = false;
                                Reason = $"cannot open parent VHD '{ParentName}': {E.Message}";
                            }
                        }
                    }
                }

                var Result = new VhdImage(Image, false, VirtualSize, DiskType, BlockSize,
                    MaxEntries, TableOffset, BitmapSize, CreatorApp, Uuid, ParentName,
                    Supported, Reason);
                Result.ParentVhd = ParentVhd;
                Result.ParentRaw = ParentRaw;
                return Result;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsPowerOfTwo(uint Value) => (Value != 0) && ((Value & (Value - 1)) == 0);

        private uint ReadBat(uint Index)
        {
            if (BatCache.TryGetValue(Index, out var Value))
                return Value;
            var Bytes = Image.ReadArray(TableOffset + (long)Index * 4, 4);
            Value = BinaryPrimitives.ReadUInt32BigEndian(Bytes.AsSpan(0, 4));
            if (BatCache.Count >= 4096)
                BatCache.Clear();
            BatCache[Index] = Value;
            return Value;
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

        private void ReadParent(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (Count <= 0)
                return;
            if (ParentVhd != null)
            {
                long Available = Math.Max(0L, Math.Min((long)Count, ParentVhd.VirtualSize - Offset));
                if (Available > 0)
                    ParentVhd.ReadBytes(Offset, Buffer, BufferOffset, (int)Available);
                if (Available < Count)
                    Array.Clear(Buffer, BufferOffset + (int)Available, Count - (int)Available);
                return;
            }
            if (ParentRaw != null)
            {
                long Available = Math.Max(0L, Math.Min((long)Count, ParentRaw.Length - Offset));
                if (Available > 0)
                {
                    var Data = ParentRaw.ReadArray(Offset, (int)Available);
                    System.Buffer.BlockCopy(Data, 0, Buffer, BufferOffset, (int)Available);
                }
                if (Available < Count)
                    Array.Clear(Buffer, BufferOffset + (int)Available, Count - (int)Available);
                return;
            }
            Array.Clear(Buffer, BufferOffset, Count);
        }

        public void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (!Readable)
                throw new InvalidOperationException(UnsupportedReason ?? "VHD image is not readable");
            if ((Offset < 0) || (Count < 0) || (Offset + Count > VirtualSize))
                throw new ArgumentOutOfRangeException(nameof(Offset));

            if (Fixed)
            {
                if (Offset + Count > Image.Length)
                    throw new InvalidDataException("Fixed VHD is truncated");
                var Data = Image.ReadArray(Offset, Count);
                System.Buffer.BlockCopy(Data, 0, Buffer, BufferOffset, Count);
                return;
            }

            bool Differencing = (ParentVhd != null) || (ParentRaw != null);
            if (Differencing)
            {
                while (Count > 0)
                {
                    uint BlockIndex = (uint)(Offset / BlockSize);
                    int InBlock = (int)(Offset % BlockSize);
                    int SectorInBlock = InBlock / 512;
                    int InSector = InBlock % 512;
                    int Chunk = Math.Min(Count, 512 - InSector);
                    if (BlockIndex >= MaxEntries)
                    {
                        ReadParent(Offset, Buffer, BufferOffset, Chunk);
                    }
                    else
                    {
                        uint Sector = ReadBat(BlockIndex);
                        if (Sector == 0xFFFFFFFFu)
                        {
                            ReadParent(Offset, Buffer, BufferOffset, Chunk);
                        }
                        else
                        {
                            long BitmapAddr = (long)Sector * 512 + (SectorInBlock / 8);
                            if ((BitmapAddr < 0) || (BitmapAddr >= Image.Length))
                                throw new InvalidDataException("VHD bitmap is outside the image");
                            byte BitmapByte = Image.ReadArray(BitmapAddr, 1)[0];
                            bool HasSector = (BitmapByte & (1 << (SectorInBlock % 8))) != 0;
                            if (!HasSector)
                            {
                                ReadParent(Offset, Buffer, BufferOffset, Chunk);
                            }
                            else
                            {
                                long DataOffset = (long)Sector * 512 + BitmapSize + InBlock;
                                if ((DataOffset < 0) || (DataOffset + Chunk > Image.Length))
                                    throw new InvalidDataException("VHD block is outside the image");
                                var Data = Image.ReadArray(DataOffset, Chunk);
                                System.Buffer.BlockCopy(Data, 0, Buffer, BufferOffset, Chunk);
                            }
                        }
                    }
                    Offset += Chunk;
                    BufferOffset += Chunk;
                    Count -= Chunk;
                }
                return;
            }

            while (Count > 0)
            {
                uint BlockIndex = (uint)(Offset / BlockSize);
                int InBlock = (int)(Offset % BlockSize);
                int Chunk = Math.Min(Count, BlockSize - InBlock);
                if (BlockIndex >= MaxEntries)
                {
                    Array.Clear(Buffer, BufferOffset, Chunk);
                }
                else
                {
                    uint Sector = ReadBat(BlockIndex);
                    if (Sector == 0xFFFFFFFFu)
                    {
                        Array.Clear(Buffer, BufferOffset, Chunk);
                    }
                    else
                    {
                        long DataOffset = (long)Sector * 512 + BitmapSize + InBlock;
                        if ((DataOffset < 0) || (DataOffset + Chunk > Image.Length))
                            throw new InvalidDataException("VHD block is outside the image");
                        if ((CachedBlockIndex != BlockIndex) || (CachedBlock == null))
                        {
                            long BlockOffset = (long)Sector * 512 + BitmapSize;
                            if ((BlockOffset < 0) || (BlockOffset + BlockSize > Image.Length))
                                throw new InvalidDataException("VHD block is outside the image");
                            CachedBlock = Image.ReadArray(BlockOffset, BlockSize);
                            CachedBlockIndex = BlockIndex;
                        }
                        System.Buffer.BlockCopy(CachedBlock, InBlock, Buffer, BufferOffset, Chunk);
                    }
                }
                Offset += Chunk;
                BufferOffset += Chunk;
                Count -= Chunk;
            }
        }

        ~VhdImage()
        {
            DisposeCore();
        }

        public void Dispose()
        {
            DisposeCore();
            GC.SuppressFinalize(this);
        }

        private void DisposeCore()
        {
            var P = ParentVhd;
            ParentVhd = null;
            if (P != null)
            {
                try { P.Dispose(); } catch { }
            }
            var R = ParentRaw;
            ParentRaw = null;
            if (R != null)
            {
                try { R.Dispose(); } catch { }
            }
            var Owned = OwnedSource;
            OwnedSource = null;
            if (Owned != null)
            {
                try { Owned.Dispose(); } catch { }
            }
        }
    }

    /// <summary>Microsoft VHD virtual disk container (image.vhd, read-only).</summary>
    public class VhdImagePlugin : CompositeImagePlugin
    {
        public override string Description => "Microsoft VHD virtual disk container (image.vhd, read-only).";

        public VhdImagePlugin() : base("image.vhd", "vhd")
        {
        }

        public override string DisplayName => "Microsoft VHD virtual disk";
        public override string[] Aliases => new[] { "vhd", "virtual-pc", "hyper-v-vhd", "vpc" };
        public override string[] Extensions => new[] { ".vhd" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 100;
        public override bool SupportWrite => false;

        public override bool DetectImage(ImageData Image) => VhdImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Vhd = VhdImage.TryParse(Image);
            if ((Vhd == null) || !Vhd.Readable)
                return Array.Empty<ContainedImage>();
            var Store = new VirtualDiskStore(Vhd);
            var Disk = new ImageData(Store, 0, Vhd.VirtualSize, "disk.img");
            return new[]
            {
                new ContainedImage("disk", ImageKind.Unknown, null, 0, Vhd.VirtualSize,
                    null, CompressionType.IH_COMP_NONE, null, "VHD virtual disk",
                    null, false, true, Disk)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Vhd = VhdImage.TryParse(Image);
            if (Vhd == null)
                yield break;
            yield return new KeyValuePair<string, string>("type",
                Vhd.Fixed ? "fixed" : ((Vhd.DiskType == 4) ? "differencing" : "dynamic"));
            yield return new KeyValuePair<string, string>("virtual-size", Vhd.VirtualSize.ToString());
            if (!Vhd.Fixed)
                yield return new KeyValuePair<string, string>("block-size", Vhd.BlockSize.ToString());
            if (!String.IsNullOrEmpty(Vhd.CreatorApp))
                yield return new KeyValuePair<string, string>("creator-app", Vhd.CreatorApp.Trim());
            if (!String.IsNullOrEmpty(Vhd.Uuid))
                yield return new KeyValuePair<string, string>("uuid", Vhd.Uuid);
            if (!String.IsNullOrEmpty(Vhd.ParentName))
                yield return new KeyValuePair<string, string>("parent", Vhd.ParentName);
            yield return new KeyValuePair<string, string>("readable", Vhd.Readable ? "true" : "false");
            if (!Vhd.Readable && !String.IsNullOrEmpty(Vhd.UnsupportedReason))
                yield return new KeyValuePair<string, string>("unsupported", Vhd.UnsupportedReason);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Vhd = VhdImage.TryParse(Image);
            if (Vhd == null)
                return null;
            string Kind = Vhd.Fixed ? "fixed" : ((Vhd.DiskType == 4) ? "differencing" : "dynamic");
            string Text = $"VHD {Kind} virtual disk, {Vhd.VirtualSize} bytes";
            if (!Vhd.Fixed)
                Text += $", block {Vhd.BlockSize}";
            if (!String.IsNullOrEmpty(Vhd.ParentName))
                Text += $", parent '{Vhd.ParentName}'";
            if (!Vhd.Readable)
                Text += " (not readable: " + (Vhd.UnsupportedReason ?? "unsupported") + ")";
            return Text;
        }
    }
}
