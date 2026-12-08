using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// HDV hard disk image (xtrs/FreHD/sdltrs): a 256-byte header followed by
    /// 256-byte sectors in cylinder order, head by head within a cylinder.
    /// Partitions are not stored in a table; each one starts with a boot sector
    /// whose second byte is FE, and its GAT describes the shape. Partitions are
    /// exposed as children laid out the way LDOS sees them: one side with
    /// <c>heads * 32</c> sectors per logical cylinder.
    /// </summary>
    public class HdvImagePlugin : CompositeImagePlugin
    {
        private const int HeaderSize = 256;
        private const int SectorSize = 256;
        private const int SectorsPerTrack = 32;
        private const byte Magic0 = 0x56;
        private const byte Magic1 = 0xCB;
        private const byte Version10 = 0x10;
        private const byte Version11 = 0x11;

        public HdvImagePlugin() : base("image.hdv", "hdv")
        {
        }

        public override string DisplayName => "TRS-80 HDV hard disk";

        public override string[] Aliases => new[] { "trs80-hdv", "hard-disk-hdv" };

        public override string[] Extensions => new[] { "hdv" };

        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension |
            DetectionCapabilities.ExplicitFormat;

        public override bool DetectImage(ImageData Image)
        {
            if (Image.Length < HeaderSize + SectorsPerTrack * SectorSize)
                return false;
            if ((Image.ReadByte(0) != Magic0) || (Image.ReadByte(1) != Magic1))
                return false;

            byte Version = Image.ReadByte(2);
            if ((Version != Version10) && (Version != Version11))
                return false;

            // Byte 6 is the media type: 0 for a hard disk.
            if (Image.ReadByte(6) != 0)
                return false;

            int Heads = ReadHeads(Image);
            if ((Heads < 1) || (Heads > 8))
                return false;

            return Image.Length >= HeaderSize + (long)Heads * SectorsPerTrack * SectorSize;
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            if (!DetectImage(Image))
                return Array.Empty<ContainedImage>();

            int Heads = ReadHeads(Image);
            int CylinderCount = ReadCylinderCount(Image, Heads);
            if ((CylinderCount < 1) || (Heads < 1))
                return Array.Empty<ContainedImage>();

            var Found = new List<HdvPartition>();
            for (int Cylinder = 0; Cylinder < CylinderCount; Cylinder++)
            {
                for (int Head = 0; Head < Heads; Head++)
                {
                    var Boot = ReadSector(Image, Heads, Cylinder, Head, 0);
                    if ((Boot == null) || (Boot[1] != 0xFE))
                        continue;

                    int DirectoryCylinder = Boot[2] & 0x7F;
                    if ((DirectoryCylinder >= CylinderCount) ||
                        (Cylinder + DirectoryCylinder >= CylinderCount))
                        continue;

                    var Gat = ReadSector(Image, Heads, Cylinder + DirectoryCylinder,
                        Head, 0);
                    if (Gat == null)
                        continue;

                    if (!TryGetLayout(Gat, Heads, Cylinder, Head, DirectoryCylinder,
                            CylinderCount, out int PartitionCylinders,
                            out int PartitionHeads))
                        continue;

                    if (Overlaps(Found, Cylinder, Head, PartitionCylinders, PartitionHeads))
                        continue;

                    Found.Add(new HdvPartition
                    {
                        Cylinder = Cylinder,
                        Head = Head,
                        Cylinders = PartitionCylinders,
                        Heads = PartitionHeads,
                        Name = ReadDiskName(Gat)
                    });
                }
            }

            if (Found.Count == 0)
                return Array.Empty<ContainedImage>();

            var BaseStore = Image.ToStore();
            var Names = MakeNames(Found);
            var Result = new ContainedImage[Found.Count];
            for (int Index = 0; Index < Found.Count; Index++)
            {
                var Partition = Found[Index];
                long Length = (long)Partition.Cylinders * Partition.Heads *
                    SectorsPerTrack * SectorSize;
                long Offset = HeaderSize + ((long)Partition.Cylinder * Heads +
                    Partition.Head) * SectorsPerTrack * SectorSize;

                var Store = new HdvPartitionStore(BaseStore, Heads,
                    Partition.Cylinder, Partition.Head, Partition.Cylinders,
                    Partition.Heads);
                var Data = new ImageData(Store, 0, Length, Names[Index]);

                Result[Index] = new ContainedImage(Names[Index], ImageKind.Unknown,
                    null, Offset, Length, null, CompressionType.IH_COMP_NONE, null,
                    "HDV partition: cylinders " + Partition.Cylinder + "-" +
                    (Partition.Cylinder + Partition.Cylinders - 1) + ", heads " +
                    Partition.Head + "-" + (Partition.Head + Partition.Heads - 1),
                    null, false, false, Data);
            }
            return Result;
        }

        public override string ReadDescription(ImageData Image)
        {
            if (!DetectImage(Image))
                return null;

            int Heads = ReadHeads(Image);
            int CylinderCount = ReadCylinderCount(Image, Heads);
            return "HDV hard disk (" + CylinderCount + " cylinders, " + Heads +
                " heads, " + (Image.Length / 1024) + " KiB)";
        }

        private static int ReadHeads(ImageData Image)
        {
            int Heads = Image.ReadByte(26);
            if (Heads != 0)
                return Heads;

            int PerCylinder = Image.ReadByte(29);
            if (PerCylinder == 0)
                PerCylinder = 256;
            return PerCylinder / SectorsPerTrack;
        }

        private static int ReadCylinderCount(ImageData Image, int Heads)
        {
            if (Heads < 1)
                return 0;

            long CylinderBytes = (long)Heads * SectorsPerTrack * SectorSize;
            long Data = Image.Length - HeaderSize;
            if (Data <= 0)
                return 0;

            return (int)((Data + CylinderBytes - 1) / CylinderBytes);
        }

        private static byte[] ReadSector(ImageData Image, int Heads, int Cylinder,
            int Head, int Sector)
        {
            long Offset = HeaderSize + ((long)Cylinder * Heads + Head) *
                SectorsPerTrack * SectorSize + (long)Sector * SectorSize;
            if ((Offset < 0) || (Offset + SectorSize > Image.Length))
                return null;
            return Image.ReadArray(Offset, SectorSize);
        }

        private static bool TryGetLayout(byte[] Gat, int DiskHeads, int Cylinder,
            int Head, int DirectoryCylinder, int DiskCylinders,
            out int PartitionCylinders, out int PartitionHeads)
        {
            PartitionCylinders = 0;
            PartitionHeads = 0;

            bool HasMediaData = (Gat[0xF5] == 3) && (Gat[0xF6] == (byte)'R') &&
                (Gat[0xF7] == (byte)'S') && (Gat[0xF8] == (byte)'H');

            int Granules;
            if (HasMediaData)
            {
                // DBLBIT: each logical cylinder is two physical ones, unsupported.
                if (((Gat[0xFA] & 0x20) != 0) || ((Gat[0xCD] & 0x20) != 0))
                    return false;

                int StartCylinder = ((Gat[0xF9] & 0x03) << 8) | Gat[0xFB];
                int StartHead = Gat[0xFA] & 0x0F;
                PartitionHeads = (Gat[0xFD] >> 5) + 1;
                int SectorsPerTrack = (Gat[0xFD] & 0x1F) + 1;
                Granules = (Gat[0xFE] >> 5) + 1;
                int SectorsPerGranule = (Gat[0xFE] & 0x1F) + 1;
                PartitionCylinders = Gat[0xFC] + 1;

                if ((StartCylinder != Cylinder) || (StartHead != Head))
                    return false;
                if ((SectorsPerTrack != HdvImagePlugin.SectorsPerTrack) ||
                    (Gat[0xFF] != DirectoryCylinder))
                    return false;
                if ((long)Granules * SectorsPerGranule !=
                    (long)PartitionHeads * SectorsPerTrack)
                    return false;
            }
            else
            {
                // Without the media block only cylinder-split partitions can be
                // recognised: the rest of the disk's heads belong to the partition.
                PartitionHeads = DiskHeads - Head;
                PartitionCylinders = Gat[0xCC] + 35;

                byte Version = Gat[0xCB];
                if ((Gat[0xCD] & 0x20) != 0)
                    return false;
                if ((Version >= 0x50) && (Version <= 0x63))
                    Granules = (Gat[0xCD] & 0x07) + 1;
                else if ((Version >= 0x31) && (Version <= 0x35))
                    Granules = PartitionHeads;
                else
                    return false;
            }

            if ((PartitionCylinders < 1) || (PartitionHeads < 1) ||
                (Granules < 1) || (Granules > 8))
                return false;
            if (Cylinder + PartitionCylinders > DiskCylinders)
                return false;
            if (Head + PartitionHeads > DiskHeads)
                return false;
            if ((DirectoryCylinder < 0) || (DirectoryCylinder >= PartitionCylinders))
                return false;

            int SectorsPerCylinder = PartitionHeads * HdvImagePlugin.SectorsPerTrack;
            return (SectorsPerCylinder % Granules) == 0;
        }

        private static string ReadDiskName(byte[] Gat)
        {
            var Chars = new char[8];
            for (int I = 0; I < Chars.Length; I++)
                Chars[I] = (char)(Gat[0xD0 + I] & 0x7F);

            string Name = new string(Chars).TrimEnd(' ');
            var Result = new StringBuilder(Name.Length);
            foreach (char C in Name)
            {
                if (((C >= 'A') && (C <= 'Z')) || ((C >= 'a') && (C <= 'z')) ||
                    ((C >= '0') && (C <= '9')) || (C == '-') || (C == '_'))
                    Result.Append(C);
                else
                    Result.Append('_');
            }
            return Result.ToString();
        }

        private static string[] MakeNames(List<HdvPartition> Partitions)
        {
            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var Result = new string[Partitions.Count];
            for (int Index = 0; Index < Partitions.Count; Index++)
            {
                string BaseName = String.IsNullOrEmpty(Partitions[Index].Name)
                    ? "partition" + (Index + 1)
                    : Partitions[Index].Name;

                string Name = BaseName;
                for (int Suffix = 2; Used.Contains(Name); Suffix++)
                    Name = BaseName + "-" + Suffix;

                Used.Add(Name);
                Result[Index] = Name;
            }
            return Result;
        }

        private static bool Overlaps(List<HdvPartition> Found, int Cylinder, int Head,
            int Cylinders, int Heads)
        {
            foreach (var Other in Found)
            {
                if ((Cylinder < Other.Cylinder + Other.Cylinders) &&
                    (Other.Cylinder < Cylinder + Cylinders) &&
                    (Head < Other.Head + Other.Heads) &&
                    (Other.Head < Head + Heads))
                    return true;
            }
            return false;
        }

        private sealed class HdvPartition
        {
            public int Cylinder;
            public int Head;
            public int Cylinders;
            public int Heads;
            public string Name;
        }

        /// <summary>
        /// Presents one HDV partition as a linear volume with one side, where
        /// logical cylinder <c>c</c> is all of the partition's heads together.
        /// Reads past the end of the image return zeros (trimmed images).
        /// </summary>
        private sealed class HdvPartitionStore : IRandomAccessStore
        {
            private readonly IRandomAccessStore Base;
            private readonly int DiskHeads;
            private readonly int CylinderOffset;
            private readonly int HeadOffset;
            private readonly long CylinderBytes;

            public long Length { get; }

            public HdvPartitionStore(IRandomAccessStore Base, int DiskHeads,
                int CylinderOffset, int HeadOffset, int Cylinders, int Heads)
            {
                this.Base = Base;
                this.DiskHeads = DiskHeads;
                this.CylinderOffset = CylinderOffset;
                this.HeadOffset = HeadOffset;
                CylinderBytes = (long)Heads * SectorsPerTrack * SectorSize;
                Length = CylinderBytes * Cylinders;
            }

            public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
            {
                if ((Offset < 0) || (Offset + Count > Length))
                    throw new ArgumentOutOfRangeException(nameof(Offset));

                while (Count > 0)
                {
                    long Cylinder = Offset / CylinderBytes;
                    long Within = Offset % CylinderBytes;
                    long Physical = HeaderSize +
                        ((CylinderOffset + Cylinder) * (long)DiskHeads + HeadOffset) *
                        SectorsPerTrack * SectorSize + Within;

                    int Chunk = (int)Math.Min(Count, CylinderBytes - Within);
                    long Available = Base.Length - Physical;
                    int Read = (int)Math.Max(0, Math.Min(Chunk, Available));

                    if (Read > 0)
                        Base.Read(Physical, Buffer, BufferOffset, Read);
                    if (Read < Chunk)
                        Array.Clear(Buffer, BufferOffset + Read, Chunk - Read);

                    Offset += Chunk;
                    BufferOffset += Chunk;
                    Count -= Chunk;
                }
            }

            public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
                throw new NotSupportedException("HDV partitions are read-only");

            public void Dispose()
            {
            }
        }
    }
}
