using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsDLink
{
    /// <summary>
    /// D-Link SEAMA firmware. Each record with an image is exposed as a child so
    /// the pipeline can detect LZMA/uboot/SquashFS inside. Read-only.
    /// </summary>
    public class NyaFsSeamaPlugin : CompositeImagePlugin
    {
        public NyaFsSeamaPlugin() : base("image.seama", "seama")
        {
        }

        public override string DisplayName => "SEAMA firmware";
        public override string[] Aliases => new[] { "dlink-seama" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private SeamaImage CacheImage;

        private SeamaImage Parse(ImageData Image)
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

                var Parsed = SeamaImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => SeamaImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            var Index = 0;

            foreach (var Record in Firmware.Records)
            {
                if ((Record.Image == null) || (Record.Image.Length == 0))
                    continue;

                Index++;
                var Name = (Index == 1) ? "image" : "image" + Index;
                var Description = String.IsNullOrEmpty(Record.Metadata)
                    ? "SEAMA image"
                    : Record.Metadata;

                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    -1, Record.Image.Length, Record.Image,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, false));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("records", Firmware.Records.Length.ToString());

            for (var I = 0; I < Firmware.Records.Length; I++)
            {
                var Record = Firmware.Records[I];
                yield return new KeyValuePair<string, string>("record" + (I + 1),
                    "meta='" + Record.Metadata + "', image=" + ((Record.Image != null) ? Record.Image.Length : 0) +
                    ((Record.Md5 != null) ? ", md5=" + Convert.ToHexString(Record.Md5).ToLowerInvariant() : ""));
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Images = 0;
            foreach (var Record in Firmware.Records)
                if ((Record.Image != null) && (Record.Image.Length > 0))
                    Images++;

            return "SEAMA firmware (" + Images + " image" + ((Images == 1) ? "" : "s") + ")";
        }
    }
}
