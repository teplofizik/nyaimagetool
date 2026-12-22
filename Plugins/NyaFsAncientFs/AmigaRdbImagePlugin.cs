using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFsAncientFs
{
    /// <summary>
    /// Amiga Rigid Disk Block (RDB/RDSK) partition table reader. Partitions
    /// are exposed as child images (lazily, without copying the whole disk),
    /// so PFS3/PFS2, OS-9 RBF, FFS/OFS and other filesystem plugins can
    /// detect their contents normally.
    /// </summary>
    public class AmigaRdbImagePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Amiga Rigid Disk Block (RDB/RDSK) partition table reader. Partitions are exposed as lazy child images for PFS3/PFS2, Amiga SFS/SFS2, OS-9, FFS/OFS and other filesystem plugins.";


        public AmigaRdbImagePlugin() : base("image.amiga-rdb", "amiga-rdb")
        {
        }

        public override string DisplayName => "Amiga Rigid Disk Block (RDB)";
        public override string[] Aliases => new[] { "rdb", "amiga-rdb", "amigahdd", "amiga-partition-table" };
        public override string[] Extensions => new[] { "rdb", "hdf", "hda" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 100;
        public override bool PreserveUnknownChildren => true;
        public override bool SupportWrite => false;

        private static List<AmigaRdbPartition> Parse(ImageData Image)
        {
            try
            {
                if (AmigaRdb.TryParse(Image, out var Parts))
                    return Parts;
            }
            catch
            {
            }
            return null;
        }

        public override bool DetectImage(ImageData Image)
        {
            return Parse(Image) != null;
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Parts = Parse(Image);
            if (Parts == null)
                return Array.Empty<ContainedImage>();
            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var Part in Parts)
            {
                if ((Part.Length <= 0) || (Part.Offset < 0) || (Part.Offset >= Image.Length))
                    continue;
                string Name = String.IsNullOrEmpty(Part.Name) ? ("partition" + Result.Count) : Part.Name;
                string Unique = Name;
                int Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);
                long Size = Math.Min(Part.Length, Image.Length - Part.Offset);
                var Window = Image.Window(Part.Offset, Size, "");
                string Description = "RDB partition '" + Unique + "': " + Part.DosTypeName +
                    ", cylinders " + Part.LowCylinder + "-" + Part.HighCylinder +
                    ", " + Part.FileSystemBlockSize + "-byte fs blocks, offset 0x" +
                    Part.Offset.ToString("x") + ", size " + Size + " bytes";
                var Options = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["dos_type"] = "0x" + Part.DosType.ToString("x8"),
                    ["dos_name"] = Part.DosTypeName,
                    ["low_cyl"] = Part.LowCylinder.ToString(),
                    ["high_cyl"] = Part.HighCylinder.ToString(),
                    ["surfaces"] = Part.Surfaces.ToString(),
                    ["sectors"] = Part.SectorsPerTrack.ToString(),
                    ["block_size"] = Part.FileSystemBlockSize.ToString()
                };
                Result.Add(new ContainedImage(Unique, ImageKind.Unknown, null,
                    Part.Offset, Size, null, CompressionType.IH_COMP_NONE, null,
                    Description, null, false, false, Window, -1, Options));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Parts = Parse(Image);
            if (Parts == null)
                yield break;
            yield return new KeyValuePair<string, string>("partitions", Parts.Count.ToString());
            foreach (var Part in Parts)
            {
                yield return new KeyValuePair<string, string>("partition_" + Part.BlockNumber,
                    Part.Name + ": " + Part.DosTypeName + " offset=0x" + Part.Offset.ToString("x") +
                    " size=" + Part.Length);
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Parts = Parse(Image);
            if (Parts == null)
                return null;
            var Names = new List<string>();
            foreach (var Part in Parts)
                Names.Add((String.IsNullOrEmpty(Part.Name) ? "?" : Part.Name) + " (" + Part.DosTypeName + ")");
            return "Amiga RDB: " + Parts.Count + " partition(s)" +
                (Names.Count > 0 ? ": " + String.Join(", ", Names) : "");
        }
    }
}
