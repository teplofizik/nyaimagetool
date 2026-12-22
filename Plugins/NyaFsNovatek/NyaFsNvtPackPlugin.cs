using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsNovatek
{
    /// <summary>
    /// Novatek NVTPACK dashcam firmware container (Viofo A119 V3 / A329S,
    /// 70mai A810S and similar). Exposes partitions as lazy children; CKSM
    /// partition headers are validated and stripped so nested BCL1/UBI
    /// payloads are detected normally.
    /// </summary>
    public sealed class NyaFsNvtPackPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Novatek NVTPACK dashcam firmware container (Viofo A119 V3 / A329S, 70mai A810S and similar). Exposes " +
            "partitions as lazy children; CKSM partition headers are validated and stripped so nested BCL1/UBI " +
            "payloads are detected normally.";

        public NyaFsNvtPackPlugin() : base("image.nvtpack", "nvtpack")
        {
        }

        public override string DisplayName => "Novatek NVTPACK dashcam firmware";
        public override string[] Aliases => new[] { "novatek-nvtpack", "nvtpack", "novatek-fw", "nvt-fw" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.ExplicitFormat;
        public override int Priority => 110;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private NvtPackImage CacheImage;

        private NvtPackImage Parse(ImageData Image)
        {
            if (Image == null)
                return null;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same)
                    return CacheImage;

                NvtPackImage Parsed = null;
                try
                {
                    Parsed = NvtPackImage.TryParse(Image);
                }
                catch
                {
                    Parsed = null;
                }

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;
                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => Parse(Image) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Part in Firmware.Partitions)
            {
                var Name = UniqueName($"part{Part.Id}.bin", Used);
                var Description = Part.IsCksm
                    ? $"NVTPACK partition id={Part.Id} (CKSM payload {Part.PayloadSize} bytes, part {Part.Size} bytes)"
                    : $"NVTPACK partition id={Part.Id} ({Part.Size} bytes)";
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Part.PayloadOffset, Part.PayloadSize, null,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, false,
                    Image.Window(Part.PayloadOffset, Part.PayloadSize, "")));
            }
            return Result.ToArray();
        }

        private static string UniqueName(string Name, HashSet<string> Used)
        {
            var Result = Name;
            var Suffix = 2;
            while (!Used.Add(Result))
            {
                var Dot = Result.LastIndexOf('.');
                Result = (Dot > 0)
                    ? Result.Substring(0, Dot) + "_" + Suffix + Result.Substring(Dot)
                    : Result + "_" + Suffix;
                Suffix++;
            }
            return Result;
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("format", "nvtpack");
            yield return new KeyValuePair<string, string>("version", $"0x{Firmware.Version:x8}");
            yield return new KeyValuePair<string, string>("partitions", Firmware.Partitions.Length.ToString());
            yield return new KeyValuePair<string, string>("checksum", $"0x{Firmware.StoredChecksum:x4}");
            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>("partition" + Part.Index,
                    $"id={Part.Id} offset=0x{Part.Offset:x} size=0x{Part.Size:x}" +
                    (Part.IsCksm ? $" cksm=0x{Part.StoredChecksum:x4} payload=0x{Part.PayloadSize:x}" : ""));
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            int Cksm = 0;
            foreach (var Part in Firmware.Partitions)
                if (Part.IsCksm)
                    Cksm++;

            return $"Novatek NVTPACK firmware ({Firmware.Partitions.Length} partitions" +
                   (Cksm > 0 ? $", {Cksm} CKSM" : "") +
                   $", {Firmware.TotalSize} bytes)";
        }
    }
}
