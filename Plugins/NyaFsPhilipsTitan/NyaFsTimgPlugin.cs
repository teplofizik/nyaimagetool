using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsPhilipsTitan
{
    /// <summary>
    /// Philips Titan OS / Novatek `TIMG` / `TIMGPKGVER40` firmware package.
    /// Components are exposed as lazy children; gzip components are unwrapped by
    /// the normal compressor detection, and NFSB components by `image.nfsb`.
    ///
    /// VER40 payloads are vendor-encrypted: they are exposed as stored (no
    /// decryption, the keys are not available).
    /// </summary>
    public class NyaFsTimgPlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Philips Titan OS / Novatek `TIMG` / `TIMGPKGVER40` firmware package. Components are exposed as lazy " +
            "children; gzip components are unwrapped by the normal compressor detection, and NFSB components by " +
            "`image.nfsb`. VER40 payloads are vendor-encrypted: they are exposed as stored (no decryption, the keys " +
            "are not available).";

        public NyaFsTimgPlugin() : base("image.timg", "timg")
        {
        }

        public override string DisplayName => "Philips Titan OS / Novatek TIMG firmware";
        public override string[] Aliases => new[] { "philips", "titan", "novatek" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private TimgImage CacheImage;

        private TimgImage Parse(ImageData Image)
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

                var Parsed = TimgImage.TryParse(Image);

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
            foreach (var Component in Firmware.Components)
            {
                if (Component.Length <= 0)
                    continue;

                var Name = (Component.Name.Length > 0) ? Component.Name : "part" + Component.Index;
                var Description = Component.Target;
                if (Component.Compression.Length > 0)
                    Description += " [" + Component.Compression + "]";
                if (Component.Encrypted)
                    Description += " (vendor-encrypted)";

                var Content = Image.Window(Component.PayloadOffset, Component.Length, Name);
                Result.Add(new ContainedImage(Name, ImageKind.Unknown, null,
                    Component.PayloadOffset, Component.Length, null,
                    CompressionType.IH_COMP_NONE, null, Description, null,
                    false, false, Content));
            }

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("format", Firmware.Format);
            yield return new KeyValuePair<string, string>("components", Firmware.Components.Length.ToString());
            if (Firmware.Format == "classic")
            {
                yield return new KeyValuePair<string, string>("payload-length", Firmware.PayloadLength.ToString());
                if (Firmware.PayloadMd5 != null)
                    yield return new KeyValuePair<string, string>("payload-md5", ToHex(Firmware.PayloadMd5));
            }
            else
            {
                yield return new KeyValuePair<string, string>("components-offset", "0x" + Firmware.ComponentsOffset.ToString("x"));
                yield return new KeyValuePair<string, string>("encrypted", "true");
            }

            foreach (var Component in Firmware.Components)
            {
                var Details = Component.Target;
                if (Component.Compression.Length > 0)
                    Details += " [" + Component.Compression + "]";
                Details += " " + Component.Length + " bytes";
                if (Component.Encrypted)
                    Details += " encrypted";
                yield return new KeyValuePair<string, string>(Component.Name.Length > 0 ? Component.Name : "part" + Component.Index, Details);
            }
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            return "Philips Titan OS/Novatek TIMG (" + Firmware.Format + "), " +
                Firmware.Components.Length + " components";
        }

        private static string ToHex(byte[] Data)
        {
            var Text = new System.Text.StringBuilder(Data.Length * 2);
            foreach (var B in Data)
                Text.Append(B.ToString("x2"));
            return Text.ToString();
        }
    }
}
