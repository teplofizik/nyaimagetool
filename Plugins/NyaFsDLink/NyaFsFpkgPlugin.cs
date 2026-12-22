using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>D-Link FPKG archive. Read-only.</summary>
    public class NyaFsFpkgPlugin : CompositeImagePlugin
    {
        public override string Description => "D-Link FPKG archive. Read-only.";

        public NyaFsFpkgPlugin() : base("image.dlink-fpkg", "dlink-fpkg")
        {
        }

        public override string DisplayName => "D-Link FPKG archive";
        public override string[] Aliases => new[] { "fpkg", "dlink-fpkg" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private FpkgImage CacheImage;

        private FpkgImage Parse(ImageData Image)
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

                var Parsed = FpkgImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => FpkgImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            foreach (var File in Firmware.Files)
            {
                Result.Add(new ContainedImage(File.Name, ImageKind.Unknown, null,
                    -1, File.Data.Length, File.Data, CompressionType.IH_COMP_NONE, null,
                    "type 0x" + File.Type.ToString("x"), null, false, false));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("name", Firmware.Name);
            yield return new KeyValuePair<string, string>("files", Firmware.Files.Length.ToString());

            foreach (var File in Firmware.Files)
                yield return new KeyValuePair<string, string>(File.Name,
                    "type 0x" + File.Type.ToString("x") + ", " + File.Data.Length + " bytes");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return "D-Link FPKG (" + Firmware.Name + ", " + Firmware.Files.Length + " files)";
        }
    }
}
