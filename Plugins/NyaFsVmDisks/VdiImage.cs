using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFsVmDisks
{
    /// <summary>VirtualBox VDI disk image (dynamic or static), read-only.</summary>
    public sealed class VdiImage : IVirtualDiskImage
    {
        private const uint VdiSignature = 0xBEDA107F;
        private const uint VdiVersion = 0x00010001;
        private const uint VdiTypeDynamic = 1;
        private const uint VdiTypeStatic = 2;
        private const uint VdiUnallocated = 0xFFFFFFFFu;
        private const uint VdiDiscarded = 0xFFFFFFFEu;

        public readonly int ImageType;
        public long VirtualSize { get; }
        public readonly int BlockSize;
        public readonly uint BlocksInImage;
        public readonly uint BlocksAllocated;
        public readonly long BmapOffset;
        public readonly long DataOffset;
        public readonly string Uuid;
        public readonly bool Readable;
        public readonly string UnsupportedReason;

        private readonly ImageData Image;
        private readonly Dictionary<uint, uint> BmapCache = new Dictionary<uint, uint>();

        private VdiImage(ImageData Image, int ImageType, long VirtualSize, int BlockSize,
            uint BlocksInImage, uint BlocksAllocated, long BmapOffset, long DataOffset,
            string Uuid, bool Readable, string UnsupportedReason)
        {
            this.Image = Image;
            this.ImageType = ImageType;
            this.VirtualSize = VirtualSize;
            this.BlockSize = BlockSize;
            this.BlocksInImage = BlocksInImage;
            this.BlocksAllocated = BlocksAllocated;
            this.BmapOffset = BmapOffset;
            this.DataOffset = DataOffset;
            this.Uuid = Uuid ?? "";
            this.Readable = Readable;
            this.UnsupportedReason = UnsupportedReason;
        }

        public static bool Detect(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 512))
                return false;
            try
            {
                var Sig = Image.ReadArray(0x40, 4);
                return BinaryPrimitives.ReadUInt32LittleEndian(Sig.AsSpan(0, 4)) == VdiSignature;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsZero(byte[] Data, int Offset, int Count)
        {
            for (int I = 0; I < Count; I++)
                if (Data[Offset + I] != 0)
                    return false;
            return true;
        }

        public static VdiImage TryParse(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 512))
                return null;
            try
            {
                var H = Image.ReadArray(0, 512);
                uint Signature = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x40, 4));
                if (Signature != VdiSignature)
                    return null;
                uint Version = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x44, 4));
                if (Version != VdiVersion)
                    return null;
                uint HeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x48, 4));
                uint ImageType = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x4C, 4));
                uint ImageFlags = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x50, 4));
                uint BmapOff = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x154, 4));
                uint DataOff = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x158, 4));
                uint SectorSize = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x168, 4));
                ulong DiskSizeValue = BinaryPrimitives.ReadUInt64LittleEndian(H.AsSpan(0x170, 8));
                uint BlockSize = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x178, 4));
                uint BlocksInImage = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x180, 4));
                uint BlocksAllocated = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(0x184, 4));

                if ((HeaderSize < 0x180) || (SectorSize != 512) ||
                    (BlockSize < 512) || (BlockSize > (1u << 30)) ||
                    !IsPowerOfTwo(BlockSize) || (BlocksInImage == 0) ||
                    ((BmapOff % 512) != 0) || ((DataOff % 512) != 0))
                    return null;
                if (DiskSizeValue == 0 || DiskSizeValue > (ulong)Int64.MaxValue)
                    return null;
                long RoundedSize = checked((long)(((DiskSizeValue + 511) / 512) * 512));
                if (RoundedSize > (long)BlocksInImage * BlockSize)
                    return null;
                if ((long)BmapOff + (long)BlocksInImage * 4 > Image.Length)
                    return null;

                bool Readable = true;
                string Reason = null;
                if ((ImageType != VdiTypeDynamic) && (ImageType != VdiTypeStatic))
                {
                    Readable = false;
                    Reason = $"unsupported VDI image type {ImageType}";
                }
                else if ((ImageFlags & ~0x1u) != 0)
                {
                    // flag 1 = blocks may be zeroed on discard; others are not expected.
                }
                // A non-zero link/parent UUID denotes a snapshot/differencing chain.
                if (!IsZero(H, 0x1A8, 16) || !IsZero(H, 0x1B8, 16))
                {
                    Readable = false;
                    Reason = "VDI snapshot/differencing chains are not supported";
                }

                string Uuid = FormatUuidLE(H, 0x188);
                return new VdiImage(Image, (int)ImageType, RoundedSize, (int)BlockSize,
                    BlocksInImage, BlocksAllocated, BmapOff, DataOff, Uuid, Readable, Reason);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsPowerOfTwo(uint Value) => (Value != 0) && ((Value & (Value - 1)) == 0);

        private static string FormatUuidLE(byte[] Data, int Offset)
        {
            var B = new byte[16];
            System.Buffer.BlockCopy(Data, Offset, B, 0, 16);
            // UUID in VDI is stored in standard Microsoft little-endian byte order.
            Array.Reverse(B, 0, 4);
            Array.Reverse(B, 4, 2);
            Array.Reverse(B, 6, 2);
            return new Guid(B).ToString();
        }

        private uint ReadBmap(uint Index)
        {
            if (BmapCache.TryGetValue(Index, out var Value))
                return Value;
            var Bytes = Image.ReadArray(BmapOffset + (long)Index * 4, 4);
            Value = BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan(0, 4));
            if (BmapCache.Count >= 4096)
                BmapCache.Clear();
            BmapCache[Index] = Value;
            return Value;
        }

        public void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (!Readable)
                throw new InvalidOperationException(UnsupportedReason ?? "VDI image is not readable");
            if ((Offset < 0) || (Count < 0) || (Offset + Count > VirtualSize))
                throw new ArgumentOutOfRangeException(nameof(Offset));

            while (Count > 0)
            {
                uint BlockIndex = (uint)(Offset / BlockSize);
                int InBlock = (int)(Offset % BlockSize);
                int Chunk = Math.Min(Count, BlockSize - InBlock);
                if (BlockIndex >= BlocksInImage)
                {
                    Array.Clear(Buffer, BufferOffset, Chunk);
                }
                else
                {
                    uint Entry = ReadBmap(BlockIndex);
                    if ((Entry == VdiUnallocated) || (Entry == VdiDiscarded) || (Entry >= VdiDiscarded))
                    {
                        Array.Clear(Buffer, BufferOffset, Chunk);
                    }
                    else
                    {
                        long DataPos = DataOffset + (long)Entry * BlockSize + InBlock;
                        if ((DataPos < 0) || (DataPos + Chunk > Image.Length))
                            throw new InvalidDataException("VDI block is outside the image");
                        var Data = Image.ReadArray(DataPos, Chunk);
                        System.Buffer.BlockCopy(Data, 0, Buffer, BufferOffset, Chunk);
                    }
                }
                Offset += Chunk;
                BufferOffset += Chunk;
                Count -= Chunk;
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>VirtualBox VDI virtual disk container (image.vdi, read-only).</summary>
    public class VdiImagePlugin : CompositeImagePlugin
    {
        public override string Description => "VirtualBox VDI virtual disk container (image.vdi, read-only).";

        public VdiImagePlugin() : base("image.vdi", "vdi")
        {
        }

        public override string DisplayName => "VirtualBox VDI virtual disk";
        public override string[] Aliases => new[] { "vdi", "virtualbox", "virtual-box", "vbox-vdi" };
        public override string[] Extensions => new[] { ".vdi" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 100;
        public override bool SupportWrite => false;

        public override bool DetectImage(ImageData Image) => VdiImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Vdi = VdiImage.TryParse(Image);
            if ((Vdi == null) || !Vdi.Readable)
                return Array.Empty<ContainedImage>();
            var Store = new VirtualDiskStore(Vdi);
            var Disk = new ImageData(Store, 0, Vdi.VirtualSize, "disk.img");
            return new[]
            {
                new ContainedImage("disk", ImageKind.Unknown, null, 0, Vdi.VirtualSize,
                    null, CompressionType.IH_COMP_NONE, null, "VDI virtual disk",
                    null, false, true, Disk)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Vdi = VdiImage.TryParse(Image);
            if (Vdi == null)
                yield break;
            yield return new KeyValuePair<string, string>("type",
                (Vdi.ImageType == 2) ? "static" : "dynamic");
            yield return new KeyValuePair<string, string>("virtual-size", Vdi.VirtualSize.ToString());
            yield return new KeyValuePair<string, string>("block-size", Vdi.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("blocks", Vdi.BlocksInImage.ToString());
            yield return new KeyValuePair<string, string>("blocks-allocated", Vdi.BlocksAllocated.ToString());
            if (!String.IsNullOrEmpty(Vdi.Uuid))
                yield return new KeyValuePair<string, string>("uuid", Vdi.Uuid);
            yield return new KeyValuePair<string, string>("readable", Vdi.Readable ? "true" : "false");
            if (!Vdi.Readable && !String.IsNullOrEmpty(Vdi.UnsupportedReason))
                yield return new KeyValuePair<string, string>("unsupported", Vdi.UnsupportedReason);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Vdi = VdiImage.TryParse(Image);
            if (Vdi == null)
                return null;
            string Text = $"VDI {(Vdi.ImageType == 2 ? "static" : "dynamic")} virtual disk, " +
                $"{Vdi.VirtualSize} bytes, block {Vdi.BlockSize}";
            if (!Vdi.Readable)
                Text += " (not readable: " + (Vdi.UnsupportedReason ?? "unsupported") + ")";
            return Text;
        }
    }
}
