using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;

namespace NyaFsPx4
{
    /// <summary>
    /// PX4 `.px4` firmware manifest: a JSON document with base64+zlib compressed
    /// firmware, parameter XML and airframe XML. Read-only.
    /// </summary>
    public sealed class NyaFsPx4Plugin : CompositeImagePlugin
    {
        public override string Description =>
            "PX4 `.px4` firmware manifest: a JSON document with base64+zlib compressed firmware, parameter XML and " +
            "airframe XML. Read-only.";

        public NyaFsPx4Plugin() : base("image.px4", "px4")
        {
        }

        public override string DisplayName => "PX4 firmware manifest";
        public override string[] Aliases => new[] { "px4", "px4fw" };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 100;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private Px4Image CacheImage;

        private Px4Image Parse(ImageData Image, bool Decode)
        {
            if (Image == null)
                return null;

            lock (CacheLock)
            {
                var Raw = Image.RawOrNull;
                var Same = (Raw != null)
                    ? (ReferenceEquals(CacheRaw, Raw) && (CacheOffset == Image.Offset) && (CacheLength == Image.Length))
                    : ReferenceEquals(CacheSource, Image);
                if (Same && ((CacheImage == null) || !Decode || (CacheImage.Image != null)))
                    return CacheImage;

                Px4Image Parsed = null;
                try
                {
                    if ((Image.Length >= 32) && (Image.Length <= Px4Image.MaxSize))
                    {
                        var Head = Image.ReadArray(0, Math.Min(Image.Length, 0x1000));
                        if (System.Text.Encoding.ASCII.GetString(Head).Contains(Px4Image.Magic, StringComparison.Ordinal))
                            Parsed = Px4Image.TryParse(Image.ReadArray(0, Image.Length), Decode);
                    }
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

        public override bool DetectImage(ImageData Image) => Parse(Image, false) != null;

        public override ContainedImage[] GetImages(ImageData Image)
        {
            var Firmware = Parse(Image, true);
            if ((Firmware == null) || (Firmware.Image == null))
                return Array.Empty<ContainedImage>();

            var Result = new List<ContainedImage>
            {
                new ContainedImage("image", ImageKind.Unknown, null,
                    0, Firmware.Image.Length, Firmware.Image,
                    CompressionType.IH_COMP_NONE, null,
                    $"PX4 firmware image ({Firmware.Image.Length} bytes)")
            };

            if ((Firmware.ParameterXml != null) && (Firmware.ParameterXml.Length > 0))
                Result.Add(new ContainedImage("parameters.xml", ImageKind.Unknown, null,
                    0, Firmware.ParameterXml.Length, Firmware.ParameterXml,
                    CompressionType.IH_COMP_NONE, null, "PX4 parameter set"));

            if ((Firmware.AirframeXml != null) && (Firmware.AirframeXml.Length > 0))
                Result.Add(new ContainedImage("airframe.xml", ImageKind.Unknown, null,
                    0, Firmware.AirframeXml.Length, Firmware.AirframeXml,
                    CompressionType.IH_COMP_NONE, null, "PX4 airframe description"));

            return Result.ToArray();
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image, false);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("magic", Firmware.MagicName);
            yield return new KeyValuePair<string, string>("board-id", Firmware.BoardId.ToString());
            yield return new KeyValuePair<string, string>("board-revision", Firmware.BoardRevision.ToString());
            if (!String.IsNullOrEmpty(Firmware.Version))
                yield return new KeyValuePair<string, string>("version", Firmware.Version);
            if (!String.IsNullOrEmpty(Firmware.Summary))
                yield return new KeyValuePair<string, string>("summary", Firmware.Summary);
            if (!String.IsNullOrEmpty(Firmware.GitIdentity))
                yield return new KeyValuePair<string, string>("git", Firmware.GitIdentity);
            if (Firmware.BuildTime > 0)
                yield return new KeyValuePair<string, string>("build-time", Firmware.BuildTime.ToString());
            yield return new KeyValuePair<string, string>("image-size", Firmware.ImageSize.ToString());
            yield return new KeyValuePair<string, string>("image-maxsize", Firmware.ImageMaxSize.ToString());
            if (Firmware.MavAutopilot > 0)
                yield return new KeyValuePair<string, string>("mav-autopilot", Firmware.MavAutopilot.ToString());
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image, false);
            if (Firmware == null)
                return null;

            var Summary = String.IsNullOrEmpty(Firmware.Summary) ? "" : $" {Firmware.Summary}";
            var Version = String.IsNullOrEmpty(Firmware.Version) ? "" : $" v{Firmware.Version}";
            return $"PX4{Summary}{Version} (board {Firmware.BoardId}, image {Firmware.ImageSize} bytes)";
        }
    }
}
