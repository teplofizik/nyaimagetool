using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsBflt
{
    /// <summary>uClinux bFLT executable. Read-only.</summary>
    public class NyaFsBfltPlugin : CompositeImagePlugin
    {
        public override string Description => "uClinux bFLT executable. Read-only.";

        public NyaFsBfltPlugin() : base("image.bflt", "bflt")
        {
        }

        public override string DisplayName => "uClinux bFLT executable";
        public override string[] Aliases => new[] { "uclinux", "bflt-exec" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private BfltImage CacheImage;

        private BfltImage Parse(ImageData Image)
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

                var Parsed = BfltImage.TryParse(Image);

                CacheRaw = Raw;
                CacheSource = (Raw == null) ? Image : null;
                CacheOffset = Image.Offset;
                CacheLength = Image.Length;
                CacheImage = Parsed;

                return Parsed;
            }
        }

        public override bool DetectImage(ImageData Image) => BfltImage.Detect(Image);

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>();
            if (Firmware.Text != null)
                Result.Add(new ContainedImage("text", ImageKind.Unknown, null, -1, Firmware.Text.Length,
                    Firmware.Text, CompressionType.IH_COMP_NONE, null, "text segment", null, false, false));
            if (Firmware.Data != null)
                Result.Add(new ContainedImage("data", ImageKind.Unknown, null, -1, Firmware.Data.Length,
                    Firmware.Data, CompressionType.IH_COMP_NONE, null, "data segment", null, false, false));
            if (Firmware.Relocations != null)
                Result.Add(new ContainedImage("relocations", ImageKind.Unknown, null, -1, Firmware.Relocations.Length,
                    Firmware.Relocations, CompressionType.IH_COMP_NONE, null,
                    Firmware.RelocCount + " relocations", null, false, false));

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("version", Firmware.Version.ToString());
            yield return new KeyValuePair<string, string>("entry", "0x" + Firmware.Entry.ToString("x"));
            yield return new KeyValuePair<string, string>("data-start", "0x" + Firmware.DataStart.ToString("x"));
            yield return new KeyValuePair<string, string>("data-end", "0x" + Firmware.DataEnd.ToString("x"));
            yield return new KeyValuePair<string, string>("bss-end", "0x" + Firmware.BssEnd.ToString("x"));
            yield return new KeyValuePair<string, string>("stack-size", Firmware.StackSize.ToString());
            yield return new KeyValuePair<string, string>("relocations", Firmware.RelocCount.ToString());
            yield return new KeyValuePair<string, string>("flags", "0x" + Firmware.Flags.ToString("x"));
            yield return new KeyValuePair<string, string>("load-into-ram", Firmware.Ram ? "yes" : "no");
            yield return new KeyValuePair<string, string>("got", Firmware.Got ? "yes" : "no");
            yield return new KeyValuePair<string, string>("gzip", Firmware.Gzip ? "yes" : "no");
            yield return new KeyValuePair<string, string>("gzdata", Firmware.GzData ? "yes" : "no");
            yield return new KeyValuePair<string, string>("build-date", "0x" + Firmware.BuildDate.ToString("x8"));
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return "uClinux bFLT (v" + Firmware.Version + ", " +
                Firmware.RelocCount + " relocations" + (Firmware.Gzip ? ", gzip" : "") + ")";
        }
    }
}
