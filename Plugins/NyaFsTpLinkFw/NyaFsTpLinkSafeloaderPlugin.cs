using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsTpLinkFw
{
    /// <summary>
    /// TP-Link safeloader factory image (preamble + MD5 + 0x1000 header +
    /// text "fwup-ptn" table + partitions). Read-only.
    /// </summary>
    public sealed class NyaFsTpLinkSafeloaderPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "TP-Link safeloader factory image (preamble + MD5 + 0x1000 header + text \"fwup-ptn\" table + partitions)." +
            "Read-only.";

        public NyaFsTpLinkSafeloaderPlugin() : base("image.tplink-safeloader", "tplink-safeloader")
        {
        }

        public override string DisplayName => "TP-Link safeloader firmware";
        public override string[] Aliases => new[] { "tplink-safeloader", "tp-link-safeloader", "safeloader", "tplink-sfw" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 108;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private TpLinkSafeloaderImage CacheImage;

        private TpLinkSafeloaderImage Parse(ImageData Image)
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

                TpLinkSafeloaderImage Parsed = null;
                try
                {
                    if (Image.Length >= TpLinkSafeloaderImage.PayloadOffset + TpLinkSafeloaderImage.PayloadTableSize)
                        Parsed = TpLinkSafeloaderImage.TryParse(Image);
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
            var Used = new HashSet<string>();
            var Skip = new HashSet<string>
            {
                "partition-table", "soft-version", "support-list", "extra-para"
            };

            foreach (var Part in Firmware.Partitions)
            {
                if ((Part.Size <= 0) || Skip.Contains(Part.Name))
                    continue;

                string Name;
                ImageKind Kind;
                if (Part.Name == "os-image")
                {
                    Name = "kernel";
                    Kind = ImageKind.Kernel;
                }
                else if (Part.Name == "file-system")
                {
                    Name = "rootfs";
                    Kind = ImageKind.Unknown;
                }
                else
                {
                    Name = Part.Name;
                    Kind = Part.Kind;
                }

                var Unique = Name;
                var Suffix = 2;
                while (!Used.Add(Unique))
                    Unique = Name + "_" + (Suffix++);

                byte[] Content = null;
                ImageData Window = null;
                if (Part.Size <= 64L * 1024 * 1024)
                    Content = Image.ReadArray(Part.Offset, Part.Size);
                else
                    Window = Image.Window(Part.Offset, Part.Size, Unique);

                var Description = $"safeloader partition {Part.Name} @0x{Part.Offset:x}";
                Result.Add(new ContainedImage(Unique, Kind, null,
                    Part.Offset, Part.Size, Content,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, false, (Content == null) ? Window : null));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("image-size", Firmware.ImageSize.ToString());
            yield return new KeyValuePair<string, string>("md5", "ok");
            if (!String.IsNullOrEmpty(Firmware.SoftVersion))
                yield return new KeyValuePair<string, string>("soft-ver", Firmware.SoftVersion);
            if (Firmware.SupportedProducts.Length > 0)
                yield return new KeyValuePair<string, string>("products", String.Join(", ", Firmware.SupportedProducts));

            foreach (var Part in Firmware.Partitions)
                yield return new KeyValuePair<string, string>("ptn." + Part.Name,
                    $"@0x{Part.Offset:x} {Part.Size} bytes");
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Version = String.IsNullOrEmpty(Firmware.SoftVersion) ? "" : $" {Firmware.SoftVersion}";
            return $"TP-Link safeloader{Version} firmware ({Firmware.Partitions.Length} partitions)";
        }
    }
}
