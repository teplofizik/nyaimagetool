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
    /// <summary>Hyper-V VHDX (generation 2) virtual disk, dynamic or fixed, read-only.</summary>
    public sealed class VhdxImage : IVirtualDiskImage
    {
        private const int HeaderSectionSize = 1024 * 1024;
        private const int Header1Offset = 64 * 1024;
        private const int Header2Offset = 128 * 1024;
        private const int RegionTable1Offset = 192 * 1024;
        private const int RegionTable2Offset = 256 * 1024;
        private const int HeaderChecksumSize = 4096;
        private const int RegionBlockSize = 64 * 1024;
        private const ulong BatFileOffsetMask = 0xFFFFFFFFFFF00000UL;
        private const int BatStateMask = 0x07;
        private const int PayloadFullyPresent = 6;
        private const int PayloadPartiallyPresent = 7;
        private const int MaxSectorsPerBlock = 1 << 23;

        private static readonly byte[] BatRegionGuid =
        {
            0x66, 0x77, 0xC2, 0x2D, 0x23, 0xF6, 0x00, 0x42,
            0x9D, 0x64, 0x11, 0x5E, 0x9B, 0xFD, 0x4A, 0x08
        };
        private static readonly byte[] MetadataRegionGuid =
        {
            0x06, 0xA2, 0x7C, 0x8B, 0x90, 0x47, 0x9A, 0x4B,
            0xB8, 0xFE, 0x57, 0x5F, 0x05, 0x0F, 0x88, 0x6E
        };
        private static readonly byte[] FileParamsGuid =
        {
            0x37, 0x67, 0xA1, 0xCA, 0x36, 0xFA, 0x43, 0x4D,
            0xB3, 0xB6, 0x33, 0xF0, 0xAA, 0x44, 0xE7, 0x6B
        };
        private static readonly byte[] VirtualSizeGuid =
        {
            0x24, 0x42, 0xA5, 0x2F, 0x1B, 0xCD, 0x76, 0x48,
            0xB2, 0x11, 0x5D, 0xBE, 0xD8, 0x3B, 0xF4, 0xB8
        };
        private static readonly byte[] Page83Guid =
        {
            0xAB, 0x12, 0xCA, 0xBE, 0xE6, 0xB2, 0x23, 0x45,
            0x93, 0xEF, 0xC3, 0x09, 0xE0, 0x00, 0xC7, 0x46
        };
        private static readonly byte[] PhysicalSectorGuid =
        {
            0xC7, 0x48, 0xA3, 0xCD, 0x5D, 0x44, 0x71, 0x44,
            0x9C, 0xC9, 0xE9, 0x88, 0x52, 0x51, 0xC5, 0x56
        };
        private static readonly byte[] LogicalSectorGuid =
        {
            0x1D, 0xBF, 0x41, 0x81, 0x6F, 0xA9, 0x09, 0x47,
            0xBA, 0x47, 0xF2, 0x33, 0xA8, 0xFA, 0xAB, 0x5F
        };

        private static readonly uint[] CrcTable = CreateCrcTable();

        public long VirtualSize { get; }
        public readonly int BlockSize;
        public readonly int LogicalSectorSize;
        public readonly int PhysicalSectorSize;
        public readonly bool Fixed;
        public readonly bool HasParent;
        public readonly string ParentName;
        public readonly string Page83;
        public readonly int FileVersion;
        public readonly bool Readable;
        public readonly string UnsupportedReason;
        public readonly long BatOffset;
        public readonly long BatEntryCount;
        public readonly long ChunkRatio;

        private readonly ImageData Image;
        private readonly Dictionary<long, ulong> BatCache = new Dictionary<long, ulong>();

        private VhdxImage(ImageData Image, long VirtualSize, int BlockSize, int LogicalSectorSize,
            int PhysicalSectorSize, bool Fixed, bool HasParent, string ParentName, string Page83,
            int FileVersion, long BatOffset, long BatEntryCount, long ChunkRatio,
            bool Readable, string UnsupportedReason)
        {
            this.Image = Image;
            this.VirtualSize = VirtualSize;
            this.BlockSize = BlockSize;
            this.LogicalSectorSize = LogicalSectorSize;
            this.PhysicalSectorSize = PhysicalSectorSize;
            this.Fixed = Fixed;
            this.HasParent = HasParent;
            this.ParentName = ParentName ?? "";
            this.Page83 = Page83 ?? "";
            this.FileVersion = FileVersion;
            this.BatOffset = BatOffset;
            this.BatEntryCount = BatEntryCount;
            this.ChunkRatio = ChunkRatio;
            this.Readable = Readable;
            this.UnsupportedReason = UnsupportedReason;
        }

        private static uint[] CreateCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int K = 0; K < 8; K++)
                    C = ((C & 1) != 0) ? (0x82F63B78u ^ (C >> 1)) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        private static uint Crc32C(byte[] Data, int Offset, int Length, int ZeroOffset = -1)
        {
            uint Crc = 0xFFFFFFFFu;
            for (int I = 0; I < Length; I++)
            {
                byte B = (I >= ZeroOffset && I < ZeroOffset + 4) ? (byte)0 : Data[Offset + I];
                Crc = CrcTable[(Crc ^ B) & 0xFF] ^ (Crc >> 8);
            }
            return Crc;
        }

        private static bool BytesEqual(byte[] Data, int Offset, byte[] Expected)
        {
            if ((Offset < 0) || (Offset + Expected.Length > Data.Length))
                return false;
            for (int I = 0; I < Expected.Length; I++)
                if (Data[Offset + I] != Expected[I])
                    return false;
            return true;
        }

        public static bool Detect(ImageData Image)
        {
            if ((Image == null) || (Image.Length < 8))
                return false;
            try
            {
                var Sig = Image.ReadArray(0, 8);
                return Encoding.ASCII.GetString(Sig, 0, 8) == "vhdxfile";
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadHeader(ImageData Image, int Offset, out ulong Sequence, out int FileVersion)
        {
            Sequence = 0;
            FileVersion = 0;
            try
            {
                if (Offset + HeaderChecksumSize > Image.Length)
                    return false;
                var H = Image.ReadArray(Offset, HeaderChecksumSize);
                if (Encoding.ASCII.GetString(H, 0, 4) != "head")
                    return false;
                uint Stored = BinaryPrimitives.ReadUInt32LittleEndian(H.AsSpan(4, 4));
                if (Crc32C(H, 0, HeaderChecksumSize, 4) != Stored)
                    return false;
                ushort LogVersion = BinaryPrimitives.ReadUInt16LittleEndian(H.AsSpan(64, 2));
                ushort Version = BinaryPrimitives.ReadUInt16LittleEndian(H.AsSpan(66, 2));
                if ((LogVersion != 0) || (Version != 1))
                    return false;
                Sequence = BinaryPrimitives.ReadUInt64LittleEndian(H.AsSpan(8, 8));
                FileVersion = Version;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static VhdxImage TryParse(ImageData Image)
        {
            if ((Image == null) || (Image.Length < HeaderSectionSize) || !Detect(Image))
                return null;
            try
            {
                bool Ok1 = TryReadHeader(Image, Header1Offset, out var Seq1, out var Ver1);
                bool Ok2 = TryReadHeader(Image, Header2Offset, out var Seq2, out var Ver2);
                if (!Ok1 && !Ok2)
                    return null;
                int FileVersion = Ok2 && (!Ok1 || Seq2 >= Seq1) ? Ver2 : Ver1;

                // Region table (try both copies).
                byte[] RegionBlock = null;
                long RegionTableOffset = -1;
                foreach (int Candidate in new[] { RegionTable1Offset, RegionTable2Offset })
                {
                    if (Candidate + RegionBlockSize > Image.Length)
                        continue;
                    var Block = Image.ReadArray(Candidate, RegionBlockSize);
                    if (Encoding.ASCII.GetString(Block, 0, 4) != "regi")
                        continue;
                    uint Stored = BinaryPrimitives.ReadUInt32LittleEndian(Block.AsSpan(4, 4));
                    if (Crc32C(Block, 0, RegionBlockSize, 4) != Stored)
                        continue;
                    RegionBlock = Block;
                    RegionTableOffset = Candidate;
                    break;
                }
                if (RegionBlock == null)
                    return null;

                uint EntryCount = BinaryPrimitives.ReadUInt32LittleEndian(RegionBlock.AsSpan(8, 4));
                if ((EntryCount == 0) || (EntryCount > 2047))
                    return null;
                long BatRegionOffset = -1, BatRegionLength = 0;
                long MetadataRegionOffset = -1, MetadataRegionLength = 0;
                for (uint I = 0; I < EntryCount; I++)
                {
                    int Base = 16 + (int)I * 32;
                    ulong FileOffset = BinaryPrimitives.ReadUInt64LittleEndian(RegionBlock.AsSpan(Base + 16, 8));
                    uint Length = BinaryPrimitives.ReadUInt32LittleEndian(RegionBlock.AsSpan(Base + 24, 4));
                    uint DataBits = BinaryPrimitives.ReadUInt32LittleEndian(RegionBlock.AsSpan(Base + 28, 4));
                    if (BytesEqual(RegionBlock, Base, BatRegionGuid))
                    {
                        BatRegionOffset = (long)FileOffset;
                        BatRegionLength = Length;
                    }
                    else if (BytesEqual(RegionBlock, Base, MetadataRegionGuid))
                    {
                        MetadataRegionOffset = (long)FileOffset;
                        MetadataRegionLength = Length;
                    }
                    else if ((DataBits & 1) != 0)
                    {
                        // Required unknown region.
                        return null;
                    }
                }
                if ((BatRegionOffset < 0) || (BatRegionLength <= 0) ||
                    (MetadataRegionOffset < 0) || (MetadataRegionLength <= 0) ||
                    (BatRegionOffset + BatRegionLength > Image.Length) ||
                    (MetadataRegionOffset + MetadataRegionLength > Image.Length))
                    return null;

                // Metadata table.
                long TableSize = Math.Min(MetadataRegionLength, 65536);
                var Meta = Image.ReadArray(MetadataRegionOffset, (int)TableSize);
                if (Encoding.ASCII.GetString(Meta, 0, 8) != "metadata")
                    return null;
                ushort MetaEntryCount = BinaryPrimitives.ReadUInt16LittleEndian(Meta.AsSpan(10, 2));
                if ((MetaEntryCount < 5) || (MetaEntryCount > 2047))
                    return null;
                long FileParamsOff = -1, FileParamsLen = 0;
                long VirtualSizeOff = -1, VirtualSizeLen = 0;
                long Page83Off = -1, Page83Len = 0;
                long LogicalOff = -1, LogicalLen = 0;
                long PhysicalOff = -1, PhysicalLen = 0;
                long ParentLocOff = -1, ParentLocLen = 0;
                for (int I = 0; I < MetaEntryCount; I++)
                {
                    int Base = 32 + I * 32;
                    if (Base + 32 > Meta.Length)
                        return null;
                    uint Offset = BinaryPrimitives.ReadUInt32LittleEndian(Meta.AsSpan(Base + 16, 4));
                    uint Length = BinaryPrimitives.ReadUInt32LittleEndian(Meta.AsSpan(Base + 20, 4));
                    if (BytesEqual(Meta, Base, FileParamsGuid))
                    {
                        FileParamsOff = Offset; FileParamsLen = Length;
                    }
                    else if (BytesEqual(Meta, Base, VirtualSizeGuid))
                    {
                        VirtualSizeOff = Offset; VirtualSizeLen = Length;
                    }
                    else if (BytesEqual(Meta, Base, Page83Guid))
                    {
                        Page83Off = Offset; Page83Len = Length;
                    }
                    else if (BytesEqual(Meta, Base, LogicalSectorGuid))
                    {
                        LogicalOff = Offset; LogicalLen = Length;
                    }
                    else if (BytesEqual(Meta, Base, PhysicalSectorGuid))
                    {
                        PhysicalOff = Offset; PhysicalLen = Length;
                    }
                    else if (BytesEqual(Meta, Base, new byte[] {
                        0x2D, 0x5F, 0xD3, 0xA8, 0x0B, 0xB3, 0x4D, 0x45,
                        0xAB, 0xF7, 0xD3, 0xD8, 0x48, 0x34, 0xAB, 0x0C }))
                    {
                        ParentLocOff = Offset; ParentLocLen = Length;
                    }
                }
                if ((FileParamsOff < 0) || (FileParamsLen < 8) ||
                    (VirtualSizeOff < 0) || (VirtualSizeLen < 8) ||
                    (LogicalOff < 0) || (LogicalLen < 4) ||
                    (PhysicalOff < 0) || (PhysicalLen < 4) ||
                    (Page83Off < 0) || (Page83Len < 16))
                    return null;

                var Params = Image.ReadArray(MetadataRegionOffset + FileParamsOff, 8);
                uint BlockSizeValue = BinaryPrimitives.ReadUInt32LittleEndian(Params.AsSpan(0, 4));
                uint ParamBits = BinaryPrimitives.ReadUInt32LittleEndian(Params.AsSpan(4, 4));
                ulong VirtualSizeValue = BinaryPrimitives.ReadUInt64LittleEndian(
                    Image.ReadArray(MetadataRegionOffset + VirtualSizeOff, 8).AsSpan(0, 8));
                uint LogicalSector = BinaryPrimitives.ReadUInt32LittleEndian(
                    Image.ReadArray(MetadataRegionOffset + LogicalOff, 4).AsSpan(0, 4));
                uint PhysicalSector = BinaryPrimitives.ReadUInt32LittleEndian(
                    Image.ReadArray(MetadataRegionOffset + PhysicalOff, 4).AsSpan(0, 4));
                var Page83Bytes = Image.ReadArray(MetadataRegionOffset + Page83Off, 16);
                string Page83 = FormatMsGuid(Page83Bytes, 0);

                if ((BlockSizeValue < 1024 * 1024) || (BlockSizeValue > 256u * 1024 * 1024) ||
                    !IsPowerOfTwo(BlockSizeValue))
                    return null;
                if ((LogicalSector != 512) && (LogicalSector != 4096))
                    return null;
                if ((PhysicalSector != 512) && (PhysicalSector != 4096))
                    return null;
                if ((VirtualSizeValue == 0) || (VirtualSizeValue > (ulong)Int64.MaxValue))
                    return null;
                long VirtualSize = (long)VirtualSizeValue;
                if ((VirtualSize % LogicalSector) != 0)
                    return null;

                bool Fixed = (ParamBits & 1) != 0;
                bool HasParent = (ParamBits & 2) != 0;
                int BlockSize = (int)BlockSizeValue;
                long SectorsPerBlock = BlockSize / LogicalSector;
                long ChunkRatio = ((long)MaxSectorsPerBlock * LogicalSector) / BlockSize;
                if ((ChunkRatio <= 0) || !IsPowerOfTwo((ulong)ChunkRatio) ||
                    !IsPowerOfTwo((ulong)SectorsPerBlock))
                    return null;
                long DataBlocks = (VirtualSize + BlockSize - 1) / BlockSize;
                long BatEntries = DataBlocks + ((DataBlocks - 1) / ChunkRatio);
                if (BatEntries * 8 > BatRegionLength)
                    return null;

                string ParentName = "";
                if ((ParentLocOff >= 0) && (ParentLocLen >= 20) &&
                    (MetadataRegionOffset + ParentLocOff + ParentLocLen <= Image.Length))
                {
                    try
                    {
                        var Loc = Image.ReadArray(MetadataRegionOffset + ParentLocOff, (int)ParentLocLen);
                        int KeyCount = BinaryPrimitives.ReadUInt16LittleEndian(Loc.AsSpan(18, 2));
                        for (int I = 0; I < KeyCount; I++)
                        {
                            int Base = 20 + I * 12;
                            if (Base + 12 > Loc.Length)
                                break;
                            uint KeyOff = BinaryPrimitives.ReadUInt32LittleEndian(Loc.AsSpan(Base, 4));
                            uint ValOff = BinaryPrimitives.ReadUInt32LittleEndian(Loc.AsSpan(Base + 4, 4));
                            ushort KeyLen = BinaryPrimitives.ReadUInt16LittleEndian(Loc.AsSpan(Base + 8, 2));
                            ushort ValLen = BinaryPrimitives.ReadUInt16LittleEndian(Loc.AsSpan(Base + 10, 2));
                            if (((long)KeyOff + KeyLen > MetadataRegionLength) ||
                                ((long)ValOff + ValLen > MetadataRegionLength) ||
                                (MetadataRegionOffset + ValOff + ValLen > Image.Length))
                                continue;
                            string Key = Encoding.Unicode.GetString(
                                Image.ReadArray(MetadataRegionOffset + KeyOff, KeyLen));
                            string Val = Encoding.Unicode.GetString(
                                Image.ReadArray(MetadataRegionOffset + ValOff, ValLen));
                            if (Key.Equals("relative_path", StringComparison.OrdinalIgnoreCase) ||
                                (String.IsNullOrEmpty(ParentName) && Key.Contains("parent_linkage")))
                                ParentName = Val;
                        }
                    }
                    catch
                    {
                        ParentName = "";
                    }
                }

                bool Readable = true;
                string Reason = null;
                if (HasParent)
                {
                    Readable = false;
                    Reason = "differencing VHDX is not supported";
                }
                return new VhdxImage(Image, VirtualSize, BlockSize, (int)LogicalSector,
                    (int)PhysicalSector, Fixed, HasParent, ParentName, Page83, FileVersion,
                    BatRegionOffset, BatEntries, ChunkRatio, Readable, Reason);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsPowerOfTwo(ulong Value) => (Value != 0) && ((Value & (Value - 1)) == 0);

        private static string FormatMsGuid(byte[] Data, int Offset)
        {
            var B = new byte[16];
            Buffer.BlockCopy(Data, Offset, B, 0, 16);
            Array.Reverse(B, 0, 4);
            Array.Reverse(B, 4, 2);
            Array.Reverse(B, 6, 2);
            return new Guid(B).ToString();
        }

        private ulong ReadBat(long Index)
        {
            if (BatCache.TryGetValue(Index, out var Value))
                return Value;
            var Bytes = Image.ReadArray(BatOffset + Index * 8, 8);
            Value = BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(0, 8));
            if (BatCache.Count >= 4096)
                BatCache.Clear();
            BatCache[Index] = Value;
            return Value;
        }

        public void ReadBytes(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if (!Readable)
                throw new InvalidOperationException(UnsupportedReason ?? "VHDX image is not readable");
            if ((Offset < 0) || (Count < 0) || (Offset + Count > VirtualSize))
                throw new ArgumentOutOfRangeException(nameof(Offset));

            while (Count > 0)
            {
                long BlockIndex = Offset / BlockSize;
                int InBlock = (int)(Offset % BlockSize);
                int Chunk = Math.Min(Count, BlockSize - InBlock);
                long BatIndex = BlockIndex + (BlockIndex / ChunkRatio);
                if (BatIndex >= BatEntryCount)
                {
                    Array.Clear(Buffer, BufferOffset, Chunk);
                }
                else
                {
                    ulong Entry = ReadBat(BatIndex);
                    int State = (int)(Entry & BatStateMask);
                    ulong FileOffset = Entry & BatFileOffsetMask;
                    if (State == PayloadFullyPresent)
                    {
                        long Pos = (long)FileOffset + InBlock;
                        if ((FileOffset == 0) || (Pos < 0) || (Pos + Chunk > Image.Length))
                            throw new InvalidDataException("VHDX payload block is outside the image");
                        var Data = Image.ReadArray(Pos, Chunk);
                        System.Buffer.BlockCopy(Data, 0, Buffer, BufferOffset, Chunk);
                    }
                    else if (State == PayloadPartiallyPresent)
                    {
                        throw new InvalidDataException("Partially present VHDX block is not supported");
                    }
                    else
                    {
                        Array.Clear(Buffer, BufferOffset, Chunk);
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

    /// <summary>Hyper-V VHDX virtual disk container (image.vhdx, read-only).</summary>
    public class VhdxImagePlugin : CompositeImagePlugin
    {
        public override string Description => "Hyper-V VHDX virtual disk container (image.vhdx, read-only).";

        public VhdxImagePlugin() : base("image.vhdx", "vhdx")
        {
        }

        public override string DisplayName => "Hyper-V VHDX virtual disk";
        public override string[] Aliases => new[] { "vhdx", "hyper-v-vhdx", "vhdx-file" };
        public override string[] Extensions => new[] { ".vhdx" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 100;
        public override bool SupportWrite => false;

        public override bool DetectImage(ImageData Image) => VhdxImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Vhdx = VhdxImage.TryParse(Image);
            if ((Vhdx == null) || !Vhdx.Readable)
                return Array.Empty<ContainedImage>();
            var Store = new VirtualDiskStore(Vhdx);
            var Disk = new ImageData(Store, 0, Vhdx.VirtualSize, "disk.img");
            Disk.SectorSizeHint = Vhdx.LogicalSectorSize;
            return new[]
            {
                new ContainedImage("disk", ImageKind.Unknown, null, 0, Vhdx.VirtualSize,
                    null, CompressionType.IH_COMP_NONE, null, "VHDX virtual disk",
                    null, false, true, Disk)
            };
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Vhdx = VhdxImage.TryParse(Image);
            if (Vhdx == null)
                yield break;
            yield return new KeyValuePair<string, string>("type", Vhdx.Fixed ? "fixed" : "dynamic");
            yield return new KeyValuePair<string, string>("virtual-size", Vhdx.VirtualSize.ToString());
            yield return new KeyValuePair<string, string>("block-size", Vhdx.BlockSize.ToString());
            yield return new KeyValuePair<string, string>("logical-sector-size", Vhdx.LogicalSectorSize.ToString());
            yield return new KeyValuePair<string, string>("physical-sector-size", Vhdx.PhysicalSectorSize.ToString());
            yield return new KeyValuePair<string, string>("version", Vhdx.FileVersion.ToString());
            if (!String.IsNullOrEmpty(Vhdx.Page83))
                yield return new KeyValuePair<string, string>("uuid", Vhdx.Page83);
            if (Vhdx.HasParent || !String.IsNullOrEmpty(Vhdx.ParentName))
                yield return new KeyValuePair<string, string>("parent", Vhdx.ParentName);
            yield return new KeyValuePair<string, string>("readable", Vhdx.Readable ? "true" : "false");
            if (!Vhdx.Readable && !String.IsNullOrEmpty(Vhdx.UnsupportedReason))
                yield return new KeyValuePair<string, string>("unsupported", Vhdx.UnsupportedReason);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Vhdx = VhdxImage.TryParse(Image);
            if (Vhdx == null)
                return null;
            string Text = $"VHDX {(Vhdx.Fixed ? "fixed" : "dynamic")} virtual disk, {Vhdx.VirtualSize} bytes, " +
                $"block {Vhdx.BlockSize}, logical sector {Vhdx.LogicalSectorSize}";
            if (Vhdx.HasParent)
                Text += ", parent '" + Vhdx.ParentName + "'";
            if (!Vhdx.Readable)
                Text += " (not readable: " + (Vhdx.UnsupportedReason ?? "unsupported") + ")";
            return Text;
        }
    }
}
