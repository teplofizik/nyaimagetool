using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsGarmin
{
    /// <summary>
    /// Garmin RGN firmware reader (older watches/Handhelds). Read-only;
    /// regions are exposed as lazy children and nested RGN payloads are
    /// detected recursively (for example region 14 fw_all.bin).
    /// </summary>
    public sealed class NyaFsGarminRgnPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Garmin RGN firmware reader (older watches/Handhelds). Read-only; regions are exposed as lazy children and " +
            "nested RGN payloads are detected recursively (for example region 14 fw_all.bin).";

        public NyaFsGarminRgnPlugin() : base("image.garmin-rgn", "garmin-rgn")
        {
        }

        public override string DisplayName => "Garmin RGN firmware";
        public override string[] Aliases => new[] { "rgn", "garmin-rgn", "garmin-rgn-firmware" };
        public override DetectionCapabilities DetectCapabilities =>
            DetectionCapabilities.Magic | DetectionCapabilities.Extension | DetectionCapabilities.ExplicitFormat;
        public override string[] Extensions => new[] { ".rgn" };
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private GarminRgnImage CacheImage;

        private GarminRgnImage Parse(ImageData Image)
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

                GarminRgnImage Parsed = null;
                try
                {
                    Parsed = GarminRgnImage.TryParse(Image);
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
            foreach (var Region in Firmware.Regions)
            {
                var Name = (Region.Name == "region")
                    ? $"region{Region.Id}.bin"
                    : $"region{Region.Id}_{Region.Name}.bin";
                var BaseName = Name;
                var Suffix = 2;
                while (!Used.Add(Name))
                    Name = System.IO.Path.GetFileNameWithoutExtension(BaseName) + "_" + Suffix++ + ".bin";

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Region.Offset, Region.Size, null, CompressionType.IH_COMP_NONE, null,
                    $"Garmin RGN region {Region.Id} ({Region.Name}, delay {Region.Delay} ms, {Region.Size} bytes)",
                    null, false, false, Image.Window(Region.Offset, Region.Size, "")));
            }
            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("format-version", $"{Firmware.FormatVersion / 100}.{Firmware.FormatVersion % 100:00}");
            if (Firmware.DataVersion != 0)
                yield return new KeyValuePair<string, string>("data-version", $"{Firmware.DataVersion / 100}.{Firmware.DataVersion % 100:00}");
            if (Firmware.AppVersion != 0)
                yield return new KeyValuePair<string, string>("app-version", $"{Firmware.AppVersion / 100}.{Firmware.AppVersion % 100:00}");
            if (!String.IsNullOrEmpty(Firmware.Builder))
                yield return new KeyValuePair<string, string>("builder", Firmware.Builder);
            if (!String.IsNullOrEmpty(Firmware.BuildDate))
                yield return new KeyValuePair<string, string>("build-date", Firmware.BuildDate);
            if (!String.IsNullOrEmpty(Firmware.BuildTime))
                yield return new KeyValuePair<string, string>("build-time", Firmware.BuildTime);
            yield return new KeyValuePair<string, string>("regions", Firmware.Regions.Length.ToString());
            foreach (var Region in Firmware.Regions)
                yield return new KeyValuePair<string, string>("region" + Region.Index,
                    $"id={Region.Id} name={Region.Name} delay={Region.Delay} offset=0x{Region.Offset:x} size={Region.Size}");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var App = Firmware.AppVersion != 0
                ? $", app {Firmware.AppVersion / 100}.{Firmware.AppVersion % 100:00}"
                : "";
            return $"Garmin RGN v{Firmware.FormatVersion / 100}.{Firmware.FormatVersion % 100:00}{App} ({Firmware.Regions.Length} regions)";
        }
    }
}
