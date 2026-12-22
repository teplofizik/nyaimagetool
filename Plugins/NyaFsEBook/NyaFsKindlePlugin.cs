using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.Linq;

namespace NyaFsEBook
{
    /// <summary>
    /// Amazon Kindle update package reader (FB01/FB02/FB03/FC02/FC04/FD03/FD04/FL01/CB01,
    /// optional SP01 signature envelope). Read-only; exposes the demunged gzip tar
    /// payload as `update.tar.gz`.
    /// </summary>
    public sealed class NyaFsKindlePlugin : CompositeImagePlugin
    {
        public override string Description =>
            "Amazon Kindle update package reader (FB01/FB02/FB03/FC02/FC04/FD03/FD04/FL01/CB01, optional SP01 " +
            "signature envelope). Read-only; exposes the demunged gzip tar payload as `update.tar.gz`.";

        public NyaFsKindlePlugin() : base("image.kindle", "kindle")
        {
        }

        public override string DisplayName => "Amazon Kindle firmware update";
        public override string[] Aliases => new[]
        {
            "kindle", "amazon-kindle", "kindle-update", "kindle-firmware",
            "sp01", "fb01", "fb02", "fb03", "fc02", "fc04"
        };
        public override DetectionCapabilities DetectCapabilities => DetectionCapabilities.Magic;
        public override int Priority => 120;

        public override bool SupportWrite => false;
        public override bool PreserveUnknownChildren => true;

        private readonly object CacheLock = new object();
        private byte[] CacheRaw;
        private ImageData CacheSource;
        private long CacheOffset;
        private long CacheLength;
        private KindleUpdateImage CacheImage;

        private KindleUpdateImage Parse(ImageData Image)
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

                KindleUpdateImage Parsed = null;
                try
                {
                    Parsed = KindleUpdateImage.TryParse(Image);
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

            var Store = new KindleDemungeStore(Image, Firmware.PayloadOffset, Firmware.PayloadSize);
            var Content = new ImageData(Store, SourceName: "update.tar.gz");
            return new[]
            {
                new ContainedImage("update.tar.gz", ImageKind.Unknown, null,
                    Firmware.PayloadOffset, Firmware.PayloadSize, null,
                    CompressionType.IH_COMP_NONE, null,
                    currentDescription(Firmware),
                    null, false, false, Content)
            };
        }

        private static string currentDescription(KindleUpdateImage Firmware)
        {
            var Wrapper = String.IsNullOrEmpty(Firmware.Wrapper) ? "" : Firmware.Wrapper + " + ";
            return $"Kindle {Wrapper}{Firmware.Magic} {Firmware.BundleType} payload (demunged gzip tar)";
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                yield break;

            yield return new KeyValuePair<string, string>("bundle", Firmware.BundleType);
            yield return new KeyValuePair<string, string>("magic", Firmware.Magic);
            if (!String.IsNullOrEmpty(Firmware.Wrapper))
            {
                yield return new KeyValuePair<string, string>("wrapper", Firmware.Wrapper);
                yield return new KeyValuePair<string, string>("signature-certificate", Firmware.SignatureCertificate.ToString());
                yield return new KeyValuePair<string, string>("signature-size", Firmware.SignatureSize.ToString());
            }
            yield return new KeyValuePair<string, string>("header-offset", $"0x{Firmware.HeaderOffset:x}");
            yield return new KeyValuePair<string, string>("payload", $"0x{Firmware.PayloadOffset:x}+0x{Firmware.PayloadSize:x}");
            if (Firmware.SourceRevision != 0)
                yield return new KeyValuePair<string, string>("source-revision", Firmware.SourceRevision.ToString());
            if (Firmware.TargetRevision != 0)
                yield return new KeyValuePair<string, string>("target-revision", Firmware.TargetRevision.ToString());
            if (Firmware.Devices.Length > 0)
                yield return new KeyValuePair<string, string>("devices", String.Join(",", Firmware.Devices.Select(D => D.ToString())));
            if (Firmware.Device != 0)
                yield return new KeyValuePair<string, string>("device", Firmware.Device.ToString());
            if (!String.IsNullOrEmpty(Firmware.HashHex))
                yield return new KeyValuePair<string, string>("hash", Firmware.HashHex);
            if (Firmware.Magic1 != 0 || Firmware.Magic2 != 0 || Firmware.Minor != 0)
            {
                yield return new KeyValuePair<string, string>("magic1", Firmware.Magic1.ToString());
                yield return new KeyValuePair<string, string>("magic2", Firmware.Magic2.ToString());
                yield return new KeyValuePair<string, string>("minor", Firmware.Minor.ToString());
            }
            if (Firmware.Platform != 0)
                yield return new KeyValuePair<string, string>("platform", Firmware.Platform.ToString());
            if (Firmware.HeaderRev != 0)
                yield return new KeyValuePair<string, string>("header-rev", Firmware.HeaderRev.ToString());
            if (Firmware.Board != 0)
                yield return new KeyValuePair<string, string>("board", Firmware.Board.ToString());
            if (Firmware.Component != 0)
                yield return new KeyValuePair<string, string>("component", Firmware.Component.ToString());
            for (var I = 0; I < Firmware.Metadata.Length; I++)
                yield return new KeyValuePair<string, string>("metadata" + I, Firmware.Metadata[I]);
        }

        public override string ReadDescription(ImageData Image)
        {
            var Firmware = Parse(Image);
            if (Firmware == null)
                return null;

            var Wrapper = String.IsNullOrEmpty(Firmware.Wrapper) ? "" : Firmware.Wrapper + " + ";
            return $"Kindle firmware ({Wrapper}{Firmware.Magic} {Firmware.BundleType}, payload {Firmware.PayloadSize} bytes)";
        }
    }
}
