using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins;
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
        public override string Description =>
            "HDV hard disk image (xtrs/FreHD/sdltrs): a 256-byte header followed by 256-byte sectors in cylinder " +
            "order, head by head within a cylinder. Partitions are not stored in a table; each one starts with a boot " +
            "sector whose second byte is FE, and its GAT describes the shape. Partitions are exposed as children laid " +
            "out the way LDOS sees them: one side with heads * 32 sectors per logical cylinder.";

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

        private static List<HdvPartition> FindPartitions(ImageData Image, out int Heads,
            out int CylinderCount)
        {
            Heads = ReadHeads(Image);
            CylinderCount = ReadCylinderCount(Image, Heads);
            var Found = new List<HdvPartition>();
            if ((CylinderCount < 1) || (Heads < 1))
                return Found;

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

            FindNewdos80Partitions(Image, Heads, CylinderCount, Found);
            return Found;
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            if (!DetectImage(Image))
                return Array.Empty<ContainedImage>();

            var Found = FindPartitions(Image, out int Heads, out int CylinderCount);
            if ((Found.Count == 0) || (CylinderCount < 1) || (Heads < 1))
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
                string SourceName = Partition.Newdos
                    ? "newdos80:spg=" + Partition.SectorsPerGranule +
                      ":gpl=" + Partition.GranulesPerLump
                    : null;
                var Data = new ImageData(Store, 0, Length, SourceName);

                string Description = Partition.Newdos
                    ? "NEWDOS/80 partition: cylinders 0-" +
                      (Partition.Cylinders - 1) + ", head " + Partition.Head
                    : "HDV partition: cylinders " + Partition.Cylinder + "-" +
                      (Partition.Cylinder + Partition.Cylinders - 1) + ", heads " +
                      Partition.Head + "-" + (Partition.Head + Partition.Heads - 1);
                Result[Index] = new ContainedImage(Names[Index], ImageKind.Unknown,
                    null, Offset, Length, null, CompressionType.IH_COMP_NONE, null,
                    Description, null, false, false, Data);
            }
            return Result;
        }

        public override bool SupportWrite => true;

        /// <summary>
        /// Rebuild the HDV image after a partition's filesystem was edited. The
        /// header and every untouched partition are copied byte for byte; the
        /// edited LDOS/LS-DOS partition is rebuilt with its original geometry.
        /// </summary>
        public override byte[] Build(BaseImageBlob Blob, PluginRegistry Plugins,
            out string Error)
        {
            Error = null;
            var Plan = Blob?.BuildPlan;
            if ((Plan?.Root?.Raw == null) || !DetectImage(new ImageData(Plan.Root.Raw)))
            {
                Error = "HDV rebuild needs the original image bytes";
                return null;
            }

            var Original = (byte[])Plan.Root.Raw.Clone();
            var Image = new ImageData(Original);
            var Found = FindPartitions(Image, out int DiskHeads, out _);
            var Names = MakeNames(Found);

            var Children = new Dictionary<string, ImageBuildNode>(StringComparer.Ordinal);
            foreach (var Child in Plan.Root.Children)
                if (!String.IsNullOrEmpty(Child.Name))
                    Children[Child.Name] = Child;

            bool Changed = false;
            for (int Index = 0; Index < Found.Count; Index++)
            {
                var Partition = Found[Index];
                if (!Children.TryGetValue(Names[Index], out var Child) || !Child.Dirty)
                    continue;

                var Source = Child.Raw;
                if ((Child.Fs == null) || (Source == null))
                {
                    Error = "The " + Names[Index] + " HDV partition cannot be written";
                    return null;
                }

                int DirectoryCylinder = Source[2] & 0x7F;
                long GatOffset = (long)DirectoryCylinder * Partition.Heads *
                    SectorsPerTrack * SectorSize;
                if (GatOffset + 256 > Source.Length)
                {
                    Error = "The " + Names[Index] + " HDV partition has no directory";
                    return null;
                }

                // Only the LDOS/LS-DOS media block is written; NEWDOS/80
                // partitions are read-only.
                if ((Source[GatOffset + 0xF5] != 3) ||
                    (Source[GatOffset + 0xF6] != (byte)'R') ||
                    (Source[GatOffset + 0xF7] != (byte)'S') ||
                    (Source[GatOffset + 0xF8] != (byte)'H'))
                {
                    Error = "The " + Names[Index] + " partition is not an LDOS/LS-DOS " +
                        "partition with a media data block; NEWDOS/80 and DOSPLUS 3 " +
                        "hard disk partitions are read-only";
                    return null;
                }

                int Granules = (Source[GatOffset + 0xFE] >> 5) + 1;
                int SectorsPerGranule = (Source[GatOffset + 0xFE] & 0x1F) + 1;

                // Keep the partition's original label and date.
                string PartitionName = Encoding.ASCII.GetString(Source,
                    (int)GatOffset + 0xD0, 8).TrimEnd();
                string PartitionDate = Encoding.ASCII.GetString(Source,
                    (int)GatOffset + 0xD8, 8).TrimEnd();
                if (!String.IsNullOrEmpty(PartitionName))
                    Child.Fs.SetFilesystemOption("trsdos", "name", PartitionName);
                if (!String.IsNullOrEmpty(PartitionDate))
                    Child.Fs.SetFilesystemOption("trsdos", "date", PartitionDate);

                if ((Partition.Cylinders < 2) || (Partition.Cylinders > 203) ||
                    (Partition.Heads < 1) || (Partition.Heads > 16))
                {
                    Error = "The " + Names[Index] + " partition is larger than an HDV " +
                        "partition can be";
                    return null;
                }

                var Writer = new TrsDosHardDiskWriter(Partition.Cylinders,
                    Partition.Heads, DirectoryCylinder, Granules, SectorsPerGranule,
                    Source[GatOffset + 0xCB], Partition.Cylinder, Partition.Head,
                    Source);
                if (!Writer.CheckFilesystem(Child.Fs))
                {
                    Error = "The modified partition does not fit the HDV geometry";
                    return null;
                }

                Writer.WriteFs(Child.Fs);
                var NewPartition = Writer.RawStream;
                if (CopyPartition(Original, NewPartition, Partition, DiskHeads))
                    Changed = true;
            }

            return Changed ? Original : (byte[])Plan.Root.Raw.Clone();
        }

        private static bool CopyPartition(byte[] Original, byte[] Partition,
            HdvPartition Location, int DiskHeads)
        {
            int Heads = Location.Heads;
            int TrackBytes = SectorsPerTrack * SectorSize;
            for (int Cylinder = 0; Cylinder < Location.Cylinders; Cylinder++)
            {
                for (int Head = 0; Head < Heads; Head++)
                {
                    long Source = ((long)Cylinder * Heads + Head) * TrackBytes;
                    long Destination = HeaderSize +
                        (((long)Location.Cylinder + Cylinder) * DiskHeads +
                         Location.Head + Head) * TrackBytes;
                    if ((Source + TrackBytes > Partition.Length) ||
                        (Destination + TrackBytes > Original.Length))
                        continue;
                    Array.Copy(Partition, Source, Original, Destination, TrackBytes);
                }
            }
            return true;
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

        /// <summary>
        /// Find NEWDOS/80 partitions. Each is one head from cylinder 0, described
        /// by a PDRIVE slot at cylinder 0, head 0, sector 2 (bit 6 of byte 13 and
        /// SPT = 32). The slot gives the cylinder count and the granule layout;
        /// the partition's own boot sector gives the directory lump. Heads that
        /// an LDOS/LS-DOS partition already covers are left alone.
        /// </summary>
        private static void FindNewdos80Partitions(ImageData Image, int Heads,
            int CylinderCount, List<HdvPartition> Found)
        {
            var Pdrive = ReadSector(Image, Heads, 0, 0, 2);
            if (Pdrive == null)
                return;

            for (int Slot = 0; Slot < 10; Slot++)
            {
                int Offset = Slot * 16;
                int DirectoryLump = Pdrive[Offset + 0];
                int LumpCount = Pdrive[Offset + 1];
                int SectorsPerGranule = Pdrive[Offset + 3];
                int SectorsPerTrackValue = Pdrive[Offset + 4];
                int GranulesPerLump = Pdrive[Offset + 5];
                int HeadByte = Pdrive[Offset + 6];
                int DirectoryLumpCopy = Pdrive[Offset + 8];
                int InterfaceBits = Pdrive[Offset + 13];
                int Cylinders = Pdrive[Offset + 14] | (Pdrive[Offset + 15] << 8);

                bool IsHardDisk = (InterfaceBits & 0x40) != 0 &&
                    SectorsPerTrackValue == 32;
                bool InRange = (DirectoryLump == DirectoryLumpCopy) &&
                    ((HeadByte & 0x07) == 0) &&
                    (SectorsPerGranule >= 1) && (SectorsPerGranule <= 32) &&
                    (GranulesPerLump >= 1) && (GranulesPerLump <= 8) &&
                    (LumpCount >= 1) && (DirectoryLump < LumpCount) &&
                    (Cylinders >= 1);
                if (!IsHardDisk || !InRange)
                    continue;

                int Head = HeadByte >> 3;
                if ((Head >= Heads) || (Cylinders > CylinderCount))
                    continue;
                if (HeadCovered(Found, Head))
                    continue;

                var Boot = ReadSector(Image, Heads, 0, Head, 0);
                if ((Boot == null) || (Boot[0] != 0x00) || (Boot[1] != 0xFE))
                    continue;

                int DirectoryLumpNumber = Boot[2];
                if (DirectoryLumpNumber >= LumpCount)
                    continue;

                int SectorsPerLump = SectorsPerGranule * GranulesPerLump;
                int ExpectedLumps = (Cylinders * 32 + SectorsPerLump - 1) /
                    SectorsPerLump;
                if (ExpectedLumps != LumpCount)
                    continue;

                int DirectorySector = DirectoryLumpNumber * SectorsPerLump;
                if (DirectorySector + 1 >= Cylinders * 32)
                    continue;

                var Gat = ReadSector(Image, Heads, DirectorySector / 32, Head,
                    DirectorySector % 32);
                if ((Gat == null) || (Gat[0xCB] != 0x82))
                    continue;

                Found.Add(new HdvPartition
                {
                    Cylinder = 0,
                    Head = Head,
                    Cylinders = Cylinders,
                    Heads = 1,
                    Newdos = true,
                    SectorsPerGranule = SectorsPerGranule,
                    GranulesPerLump = GranulesPerLump,
                    Name = ReadDiskName(Gat)
                });
            }
        }

        private static bool HeadCovered(List<HdvPartition> Found, int Head)
        {
            foreach (var Other in Found)
                if ((Head >= Other.Head) && (Head < Other.Head + Other.Heads))
                    return true;
            return false;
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
            public bool Newdos;
            public int SectorsPerGranule;
            public int GranulesPerLump;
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
