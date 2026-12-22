using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsMStar
{
    /// <summary>
    /// 70mai/MStar "PackTime" dashcam firmware reader (U-Boot upgrade script
    /// + partitions). Exposes `script.txt` and each partition as a lazy child;
    /// nested uImage, gzip cpio, SquashFS, UBIFS and CIS payloads are detected
    /// normally.
    /// </summary>
    public sealed class NyaFsPackTimePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "70mai/MStar \"PackTime\" dashcam firmware reader (U-Boot upgrade script + partitions). Exposes" +
            "`script.txt` and each partition as a lazy child; nested uImage, gzip cpio, SquashFS, UBIFS and CIS" +
            "payloads are detected normally.";

        public NyaFsPackTimePlugin() : base("image.packtime", "packtime")
        {
        }

        public override string DisplayName => "MStar/70mai PackTime dashcam firmware";
        public override string[] Aliases => new[] { "packtime", "mstar-pack", "70mai-fw", "70mai-firmware", "sd-upgrade" };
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
        private MStarPackImage CacheImage;

        private MStarPackImage Parse(ImageData Image)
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

                MStarPackImage Parsed = null;
                try
                {
                    Parsed = MStarPackImage.TryParse(Image);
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
            string ScriptName = UniqueName("script.txt", Used);
            Result.Add(new ContainedImage(ScriptName, ImageKind.Unknown, null,
                0, Firmware.ScriptSize, null, CompressionType.IH_COMP_NONE, null,
                "PackTime U-Boot upgrade script", null, false, false,
                Image.Window(0, Firmware.ScriptSize, "")));

            foreach (var Part in Firmware.Partitions)
            {
                var Name = UniqueName(Part.Name + ".bin", Used);
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Part.Offset, Part.Size, null, CompressionType.IH_COMP_NONE, null,
                    $"PackTime partition {Part.RawName} ({Part.Kind}, {Part.Size} bytes @0x{Part.Offset:x})",
                    null, false, false,
                    Image.Window(Part.Offset, Part.Size, "")));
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

            yield return new KeyValuePair<string, string>("format", "70mai-pack");
            yield return new KeyValuePair<string, string>("pack-time", Firmware.PackTime);
            yield return new KeyValuePair<string, string>("storage", Firmware.Storage);
            yield return new KeyValuePair<string, string>("partitions", Firmware.Partitions.Length.ToString());
            yield return new KeyValuePair<string, string>("script-size", Firmware.ScriptSize.ToString());
            if (Firmware.HasFooter && Firmware.FooterMd5.Length > 0)
                yield return new KeyValuePair<string, string>("my-md5", Firmware.FooterMd5);
            if (Firmware.HasFooter && Firmware.FooterFileSize >= 0)
                yield return new KeyValuePair<string, string>("file-size", Firmware.FooterFileSize.ToString());
            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>("partition" + Part.Index,
                    $"name={Part.Name} offset=0x{Part.Offset:x} size=0x{Part.Size:x} type={Part.Kind}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return $"MStar/70mai PackTime firmware ({Firmware.Storage}, {Firmware.Partitions.Length} partitions, pack {Firmware.PackTime})";
        }
    }
}
